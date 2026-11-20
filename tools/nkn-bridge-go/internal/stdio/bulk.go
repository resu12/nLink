package stdio

import (
	"crypto/rand"
	"errors"
	"io"
	"math"
	"slices"
	"sync"
	"time"
	"unicode/utf16"
)

const (
	defaultFanoutSlots = 4
	maxBulkSlots       = 8
	bulkSampleWindow   = 2 * time.Second
	firstBulkBackoff   = 100 * time.Millisecond
	maxBulkBackoff     = 750 * time.Millisecond
	maxBulkRetries     = 32
)

// ErrBulkNotReady is the offline lane's retryable SDK result, not delivery evidence.
var ErrBulkNotReady = errors.New("client not ready")

type bulkItem struct {
	queuedSend
	retries int
}

type bulkStart struct {
	item       bulkItem
	dequeuedMs int64
	entered    chan struct{}
	selection  *bulkSelection
	fellBack   bool
}

// The ordered starter owns the cursor. Each policy installation gets its own
// cursor so entries reserved under an earlier policy cannot advance its replacement.
type bulkSelection struct {
	mode   string
	sender bulkSubclientSender
	cursor int
}

type bulkSubclientSender interface {
	DirectSender // Ordinary send on the same bulk lane after all selected sends reject.
	ReadyClientIDs() []string
	BeginSendWithClient(id, destination string, payload []byte, noReply bool, messageID []byte) (func() error, error)
}

func (r *bulkSelection) nextIDs() []string {
	if r.sender == nil {
		return nil
	}
	ids := slices.Clone(r.sender.ReadyClientIDs())
	if len(ids) == 0 {
		return nil
	}
	// JavaScript Array.sort compares strings by UTF-16 code units.
	slices.SortFunc(ids, func(a, b string) int {
		return slices.Compare(utf16.Encode([]rune(a)), utf16.Encode([]rune(b)))
	})
	if r.mode == "single" {
		return ids[:1]
	}
	i := r.cursor % len(ids)
	r.cursor = (i + 1) % len(ids)
	return slices.Concat(ids[i:], ids[:i])
}

type bulkSendCounts struct {
	enqueued, single, roundRobin, redundant2, fanout, fallback, failures, clears int
	payloadBytesEnqueued, payloadBytesSent                                       int64
}

// Occupancy observations alone do not trigger a retirement flush.
type bulkOccupancyWindow struct {
	inFlightMax, inFlightBytesMax                           int
	samples, inFlightSum, idleSlotSamples, saturatedSamples int
}

// Unlike media, bulk congestion is not an eviction policy.
type bulkQueue struct {
	concurrency      int
	selection        *bulkSelection
	counts           bulkSendCounts
	waiting          []bulkItem
	retryAt          time.Time
	retryWakePending bool
	backoff          time.Duration
	reserved         chan bulkStart
	lastEntry        <-chan struct{}
	starterDone      chan struct{}
	bytes            int
	inFlight         int
	inFlightBytes    int
	occupancy        bulkOccupancyWindow
	drainWakes       int // Diagnostic only; does not trigger a retirement flush.
	lastEnqueueMs    int64
	enqueueGapsMs    []int64
	frameToEnqueueMs []int64
	queueWaitMs      []int64
	sendStartDelayMs []int64
	sendDurationMs   []int64
	stop             chan struct{}
	workers          sync.WaitGroup
}

func (q *bulkQueue) oldestQueuedAgeMs() int64 {
	if len(q.waiting) == 0 {
		return 0
	}
	return time.Since(q.waiting[0].queuedAt).Milliseconds()
}

func (q *bulkQueue) snapshot(cleared int) record {
	depth := len(q.waiting)
	age := q.oldestQueuedAgeMs()
	remaining := max(0, (time.Until(q.retryAt) + time.Millisecond - 1).Milliseconds())
	return record{"event": "bulk_queue_state", "queueDepth": depth, "queuedBytes": q.bytes,
		"oldestQueuedAgeMs": age, "inFlight": q.inFlight, "inFlightBytes": q.inFlightBytes,
		"configuredConcurrency": q.concurrency, "effectiveConcurrency": q.concurrency, "clearedSinceLast": cleared,
		"transientNotReady": remaining > 0, "transientNotReadyRemainingMs": remaining,
		"congested": depth >= 64 || q.bytes >= 4*1024*1024 || age >= 250,
		"severe":    depth >= 192 || q.bytes >= 12*1024*1024 || age >= 1000}
}

func (q *bulkQueue) retirementSnapshot(cleared int) record {
	r := q.snapshot(cleared)
	// Node restores its default during closeClient, before reporting the clear.
	// This describes teardown; it does not grant the fixture four send slots.
	r["configuredConcurrency"], r["effectiveConcurrency"] = 4, 4
	return r
}

func (q *bulkQueue) observeInFlight() {
	o := &q.occupancy
	o.inFlightMax = max(o.inFlightMax, q.inFlight)
	o.inFlightBytesMax = max(o.inFlightBytesMax, q.inFlightBytes)
	o.samples++
	o.inFlightSum += q.inFlight
	o.idleSlotSamples += max(0, q.concurrency-q.inFlight)
	if q.inFlight >= q.concurrency {
		o.saturatedSamples++
	}
}

func bulkDurationStats(samples []int64) (avg, median, p95, maximum int64) {
	n := len(samples)
	if n == 0 {
		return -1, -1, -1, -1
	}
	slices.Sort(samples)
	var sum int64
	for _, ms := range samples {
		sum += ms
	}
	avg = (sum + int64(n)/2) / int64(n)
	median = (samples[(n-1)/2] + samples[n/2] + 1) / 2 // Round half up, as in Node.
	return avg, median, samples[n-1-n/20], samples[n-1]
}

// Consume an accounting window under publication, or after retirement
// has joined the queue's sampler and workers.
func (q *bulkQueue) takeSendSummary() record {
	q.observeInFlight()
	o := q.occupancy
	q.occupancy = bulkOccupancyWindow{}
	// Node uses the limit at emission for utilization, but the limit at each sample for idle slots and saturation.
	utilization := min(100, int(math.Round(float64(o.inFlightSum)/float64(o.samples*q.concurrency)*100)))
	saturation := int(math.Round(float64(o.saturatedSamples) / float64(o.samples) * 100))
	w := q.counts
	q.counts = bulkSendCounts{}
	drainWakes := q.drainWakes
	q.drainWakes = 0
	gapP95, gapMax := int64(-1), int64(-1)
	if n := len(q.enqueueGapsMs); n > 0 {
		slices.Sort(q.enqueueGapsMs)
		gapP95 = q.enqueueGapsMs[n-1-n/20] // Nearest rank: ceil(0.95*n) - 1.
		gapMax = q.enqueueGapsMs[n-1]
	}
	q.enqueueGapsMs = nil
	ingressAvg, ingressMedian, ingressP95, ingressMax := bulkDurationStats(q.frameToEnqueueMs)
	q.frameToEnqueueMs = nil
	waitAvg, waitMedian, waitP95, waitMax := bulkDurationStats(q.queueWaitMs)
	q.queueWaitMs = nil
	startAvg, startMedian, startP95, startMax := bulkDurationStats(q.sendStartDelayMs)
	q.sendStartDelayMs = nil
	sendAvg, sendMedian, sendP95, sendMax := bulkDurationStats(q.sendDurationMs)
	q.sendDurationMs = nil
	mode := "fanout"
	if q.selection != nil {
		mode = q.selection.mode
	}
	// Like Node, normalize by the nominal interval even for a retirement flush.
	payloadRate := func(n int64) int64 { return int64(math.Round(float64(n) / bulkSampleWindow.Seconds())) }
	return record{"event": "bridge_bulk_send_summary", "send_mode": mode,
		"queue_depth": len(q.waiting), "queued_bytes": q.bytes, "oldest_queued_age_ms": q.oldestQueuedAgeMs(),
		"in_flight": q.inFlight, "in_flight_bytes": q.inFlightBytes,
		"in_flight_max": o.inFlightMax, "in_flight_bytes_max": o.inFlightBytesMax,
		"worker_utilization_percent": utilization, "worker_idle_slot_samples": o.idleSlotSamples, "worker_saturation_percent": saturation,
		"drain_wake_count":         drainWakes,
		"inter_enqueue_gap_p95_ms": gapP95, "inter_enqueue_gap_max_ms": gapMax,
		"binary_send_frame_observed_to_queue_enqueue_avg_ms": ingressAvg, "binary_send_frame_observed_to_queue_enqueue_median_ms": ingressMedian,
		"binary_send_frame_observed_to_queue_enqueue_p95_ms": ingressP95, "binary_send_frame_observed_to_queue_enqueue_max_ms": ingressMax,
		"queue_enqueue_to_queue_dequeue_avg_ms": waitAvg, "queue_enqueue_to_queue_dequeue_median_ms": waitMedian,
		"queue_enqueue_to_queue_dequeue_p95_ms": waitP95, "queue_enqueue_to_queue_dequeue_max_ms": waitMax,
		"queue_dequeue_to_bulk_send_started_avg_ms": startAvg, "queue_dequeue_to_bulk_send_started_median_ms": startMedian,
		"queue_dequeue_to_bulk_send_started_p95_ms": startP95, "queue_dequeue_to_bulk_send_started_max_ms": startMax,
		"bulk_send_started_to_bulk_send_resolved_avg_ms": sendAvg, "bulk_send_started_to_bulk_send_resolved_median_ms": sendMedian,
		"bulk_send_started_to_bulk_send_resolved_p95_ms": sendP95, "bulk_send_started_to_bulk_send_resolved_max_ms": sendMax,
		"send_p95_ms": sendP95, "send_max_ms": sendMax,
		"configured_concurrency": q.concurrency, "effective_concurrency": q.concurrency, "frames_enqueued": w.enqueued,
		"payload_bytes_enqueued": w.payloadBytesEnqueued, "payload_bytes_sent": w.payloadBytesSent,
		"payload_bytes_enqueued_per_second": payloadRate(w.payloadBytesEnqueued),
		"payload_bytes_per_second":          payloadRate(w.payloadBytesSent), "sample_window_ms": bulkSampleWindow.Milliseconds(),
		"frames_sent": w.single + w.roundRobin + w.redundant2 + w.fanout, "send_mode_single_frames": w.single,
		"send_mode_round_robin_frames": w.roundRobin, "send_mode_redundant2_frames": w.redundant2,
		"send_mode_fanout_frames": w.fanout, "send_mode_fallback_frames": w.fallback, "send_failures": w.failures, "queue_clears": w.clears}
}

// Called under the publication lock, only for an explicit policy or a valid bulk frame.
func (b *bridge) ensureBulkQueueLocked(s *session) *bulkQueue {
	if s.bulk == nil {
		s.bulk = &bulkQueue{concurrency: s.connectBulkSlots, selection: s.connectBulkSelection, stop: make(chan struct{}), reserved: make(chan bulkStart, maxBulkSlots), starterDone: make(chan struct{})}
		s.bulk.workers.Add(2)
		go b.sampleBulkAge(s)
		go b.startBulkInOrder(s)
	}
	return s.bulk
}

func (b *bridge) enableBulkQueue(s *session, c command, concurrency int, selection *bulkSelection) error {
	b.lockPublication()
	defer b.unlockPublication()
	q := b.ensureBulkQueueLocked(s)
	q.concurrency = concurrency
	q.selection = selection
	if w := b.transportHealth; w != nil {
		w.observeBulkPolicy(q.selection, q.concurrency)
	}
	if err := b.emitLocked(q.snapshot(0)); err != nil {
		return err
	}
	return b.emitLocked(ack(c))
}

// A stalled SDK send may leave no enqueue/dequeue transitions to report age.
func (b *bridge) sampleBulkAge(s *session) {
	q := s.bulk
	defer q.workers.Done()
	tick := time.NewTicker(bulkSampleWindow)
	defer tick.Stop()
	for {
		select {
		case <-q.stop:
			return
		case <-tick.C:
			b.lockPublication()
			if b.current != s || b.out.failure() != nil {
				b.unlockPublication()
				return
			}
			if len(q.waiting) > 0 {
				_ = b.emitLocked(q.snapshot(0)) // A failed protocol write interrupts Run.
			}
			_ = b.emitLocked(q.takeSendSummary())
			b.unlockPublication()
		}
	}
}

func (q *bulkQueue) beginSend(dequeuedMs int64) bulkItem {
	item := q.waiting[0]
	q.queueWaitMs = append(q.queueWaitMs, max(0, dequeuedMs-item.queuedAt.UnixMilli()))
	q.waiting[0] = bulkItem{}
	q.waiting = q.waiting[1:]
	q.bytes -= len(item.payload)
	q.inFlight++
	q.inFlightBytes += len(item.payload)
	q.observeInFlight()
	return item
}

func (b *bridge) enqueueBulk(s *session, dst string, payload []byte) error {
	observedMs := time.Now().UnixMilli() // readSend has already read and validated the complete frame.
	b.lockPublication()
	q := b.ensureBulkQueueLocked(s)
	now := time.Now()
	q.waiting = append(q.waiting, bulkItem{queuedSend: queuedSend{dst, payload, now}})
	q.bytes += len(payload)
	nowMs := now.UnixMilli()
	q.frameToEnqueueMs = append(q.frameToEnqueueMs, max(0, nowMs-observedMs))
	if q.counts.enqueued > 0 { // Never pair enqueues across summary windows.
		q.enqueueGapsMs = append(q.enqueueGapsMs, max(0, nowMs-q.lastEnqueueMs))
	}
	q.lastEnqueueMs = nowMs
	q.counts.enqueued++
	q.counts.payloadBytesEnqueued += int64(len(payload))
	err := b.emitLocked(q.snapshot(0))
	if err == nil {
		err = b.fillBulkSlotsLocked(s)
	}
	// Capture only entries already reserved at this enqueue, never future
	// refills or SDK completions. Release publication for inline lane callbacks.
	entered := q.lastEntry
	b.unlockPublication()
	if err != nil || entered == nil {
		return err
	}
	select {
	case <-entered:
	case <-q.starterDone:
	case <-b.out.failed: // Run must reach Close even if BeginSend is waiting for retirement.
	}
	return b.out.failure()
}

func (b *bridge) fillBulkSlotsLocked(s *session) error {
	q := s.bulk
	q.drainWakes++ // Count checks even when all slots are occupied or the queue is empty.
	if time.Now().Before(q.retryAt) {
		b.armBulkRetryLocked(s)
		return nil
	}
	q.retryAt = time.Time{}
	for q.inFlight < q.concurrency && len(q.waiting) > 0 {
		dequeuedMs := time.Now().UnixMilli()
		item := q.beginSend(dequeuedMs)
		if err := b.emitLocked(q.snapshot(0)); err != nil {
			return err
		}
		start := bulkStart{item: item, dequeuedMs: dequeuedMs, entered: make(chan struct{}), selection: q.selection}
		q.lastEntry = start.entered
		q.reserved <- start // Never blocks: each reserved item already occupies a slot.
	}
	return nil
}

func (b *bridge) startBulkInOrder(s *session) {
	q := s.bulk
	defer q.workers.Done()
	defer close(q.starterDone)
	for {
		select {
		case <-q.stop:
			return
		case start := <-q.reserved:
			b.lockPublication()
			if b.current != s || b.out.failure() != nil {
				b.unlockPublication()
				return
			}
			startedMs := time.Now().UnixMilli()
			q.sendStartDelayMs = append(q.sendStartDelayMs, max(0, startedMs-start.dequeuedMs))
			b.unlockPublication()
			var wait func() error
			var err error
			if start.selection != nil {
				wait, err = b.beginSelectedBulkSend(s, &start)
			} else {
				wait, err = s.lanes[2].BeginSend(start.item.destination, start.item.payload)
			}
			if wait == nil || err != nil {
				b.finishBulk(s, start, startedMs, err) // An inline completion no longer owns a slot.
			} else {
				q.workers.Add(1)
				go func() {
					defer q.workers.Done()
					err := wait()
					b.finishBulk(s, start, startedMs, err)
				}()
			}
			close(start.entered)
		}
	}
}

// Reserve the sequence and enter its first SDK call on the ordered starter.
// Subsequent choices wait only on this frame, not on the starter or another slot.
func (b *bridge) beginSelectedBulkSend(s *session, start *bulkStart) (func() error, error) {
	r := start.selection
	ids := r.nextIDs()
	send := func(id string, messageID []byte) (func() error, error) {
		return r.sender.BeginSendWithClient(id, start.item.destination, start.item.payload, true, messageID)
	}
	fallback := func() (func() error, error) {
		b.lockPublication()
		if b.current != s || b.out.failure() != nil {
			b.unlockPublication()
			return nil, io.ErrClosedPipe
		}
		start.fellBack = true
		s.bulk.counts.fallback++
		b.unlockPublication()
		if sender, ok := s.lanes[2].(DirectSender); ok {
			return sender.BeginDirectSend(start.item.destination, start.item.payload, true)
		}
		return s.lanes[2].BeginSend(start.item.destination, start.item.payload)
	}
	if len(ids) == 0 {
		return fallback()
	}
	if r.mode == "redundant2" {
		// Admit both SDK calls before waiting. They share a message ID and one queue slot.
		var messageID [16]byte
		rand.Read(messageID[:])
		var pending []func() error
		accepted := false
		for _, id := range ids[:min(2, len(ids))] {
			wait, err := send(id, messageID[:])
			if err == nil {
				if wait == nil {
					accepted = true
				} else {
					pending = append(pending, wait)
				}
			}
		}
		settle := func() (func() error, error) {
			for _, wait := range pending {
				if wait() == nil {
					accepted = true
				}
			}
			if accepted {
				return nil, nil
			}
			return fallback()
		}
		if len(pending) == 0 {
			return settle()
		}
		return func() error { return awaitSend(settle()) }, nil
	}
	wait, err := send(ids[0], nil)
	if wait == nil && err == nil {
		return nil, nil
	}
	return func() error {
		if awaitSend(wait, err) == nil {
			return nil
		}
		for _, id := range ids[1:] {
			select {
			case <-s.bulk.stop:
				return io.ErrClosedPipe
			case <-b.out.failed:
				return b.out.failure()
			default:
			}
			if awaitSend(send(id, nil)) == nil {
				return nil
			}
		}
		return awaitSend(fallback())
	}, nil
}

// Node keeps one wake pending even if another send succeeds or extends the hold.
func (b *bridge) armBulkRetryLocked(s *session) {
	q := s.bulk
	if !q.retryWakePending {
		q.retryWakePending = true
		q.workers.Add(1)
		go b.wakeBulkRetry(s, q.retryAt)
	}
}

func (b *bridge) wakeBulkRetry(s *session, deadline time.Time) {
	q := s.bulk
	defer q.workers.Done()
	timer := time.NewTimer(time.Until(deadline))
	defer timer.Stop()
	select {
	case <-q.stop:
		return
	case <-b.out.failed:
		return
	case <-timer.C:
	}
	b.lockPublication()
	defer b.unlockPublication()
	if b.current == s && b.out.failure() == nil {
		q.retryWakePending = false
		if b.emitLocked(q.snapshot(0)) == nil {
			_ = b.fillBulkSlotsLocked(s)
		}
	}
}

func (b *bridge) finishBulk(s *session, start bulkStart, startedMs int64, sendErr error) {
	durationMs := max(0, time.Now().UnixMilli()-startedMs) // Exclude time waiting for publication.
	q := s.bulk
	item := start.item
	b.lockPublication()
	defer b.unlockPublication()
	if b.out.failure() != nil {
		return
	}
	q.sendDurationMs = append(q.sendDurationMs, durationMs) // One sample per attempt, including rejections.
	if sendErr == nil {
		// Reconnect joins this worker before flushing its queue's final counts.
		b.recordTransportFrameSent()
		q.counts.payloadBytesSent += int64(len(item.payload))
		if start.selection == nil || start.fellBack {
			q.counts.fanout++
		} else if start.selection.mode == "single" {
			q.counts.single++
		} else if start.selection.mode == "redundant2" {
			q.counts.redundant2++
		} else {
			q.counts.roundRobin++
		}
	}
	if b.current != s {
		return
	}
	if sendErr == nil {
		q.retryAt = time.Time{}
		q.backoff = 0
	} else if errors.Is(sendErr, ErrBulkNotReady) && item.retries < maxBulkRetries {
		item.retries++
		q.waiting = slices.Insert(q.waiting, 0, item)
		q.bytes += len(item.payload)
		if q.backoff == 0 {
			q.backoff = firstBulkBackoff
		} else {
			q.backoff = min(2*q.backoff, maxBulkBackoff)
		}
		q.retryAt = time.Now().Add(q.backoff)
		b.armBulkRetryLocked(s) // stdout may block past retryAt while publishing the rejection.
		if b.emitLocked(record{"event": "bulk_transient_not_ready", "attempt": item.retries, "backoff_ms": q.backoff.Milliseconds(),
			"queue_depth": len(q.waiting), "in_flight": q.inFlight}) != nil || b.emitLocked(q.snapshot(0)) != nil {
			return
		}
	} else {
		q.counts.failures++
		b.unlockPublication()
		_ = b.diagnostic("Bulk queue send failed: send rejected.\n")
		b.lockPublication()
		if b.current != s || b.out.failure() != nil {
			return
		}
	}
	q.inFlight--
	q.inFlightBytes -= len(item.payload)
	q.observeInFlight()
	if b.emitLocked(q.snapshot(0)) == nil {
		_ = b.fillBulkSlotsLocked(s)
	}
}
