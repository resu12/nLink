package stdio

import (
	"math"
	"math/big"
	"os"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// Preserve stdin order for prompt SDK entry, but never require a stuck BeginSend
// to return before stdin can dispatch reconnect or reconnect can call Close.
// This grace covers admission only, not delivery or asynchronous completion.
const controlAdmissionGrace = 100 * time.Millisecond

const controlSampleWindow = 2 * time.Second

// Node samples control sends per bridge process, not per connection.
type controlSendWindow struct {
	ingressNow                                                  func() time.Time // Frame observation and enqueue timestamps for diagnostics, never send deadlines.
	mu                                                          sync.Mutex
	frames, bytes, failures, clears                             int64
	depth, inFlight                                             int
	queuedBytes, oldestQueuedAtMs                               int64
	frameToEnqueueMs, queueWaitMs, startDelayMs, sendDurationMs []int64
}

// Gauges describe the current FIFO, not totals for the two-second window.
func (w *controlSendWindow) setFrontLocked(waiting []controlSend) {
	w.depth = len(waiting)
	w.oldestQueuedAtMs = 0
	if w.depth > 0 {
		w.oldestQueuedAtMs = waiting[0].queuedAtMs
	}
}

func (w *controlSendWindow) enqueue(waiting []controlSend, payloadBytes int, ingressMs int64) {
	w.mu.Lock()
	w.frameToEnqueueMs = append(w.frameToEnqueueMs, ingressMs)
	w.setFrontLocked(waiting)
	if len(waiting) == 0 { // An idle FIFO dispatches the accepted head immediately.
		w.inFlight = 1
		w.queueWaitMs = append(w.queueWaitMs, 0)
	} else {
		w.queuedBytes += int64(payloadBytes)
	}
	w.mu.Unlock()
}

// A follower leaving the FIFO is not a second frame enqueue.
func (w *controlSendWindow) dispatch(waiting []controlSend, removedBytes int, waitMs int64) {
	w.mu.Lock()
	w.setFrontLocked(waiting)
	w.queuedBytes -= int64(removedBytes)
	w.inFlight = 1
	w.queueWaitMs = append(w.queueWaitMs, waitMs)
	w.mu.Unlock()
}

func (w *controlSendWindow) startSend(dequeuedMs int64) time.Time {
	w.mu.Lock()
	startedAt := time.Now()
	w.startDelayMs = append(w.startDelayMs, max(0, startedAt.UnixMilli()-dequeuedMs))
	w.mu.Unlock()
	return startedAt
}

func (w *controlSendWindow) finishSend(payloadBytes int, failed, retiredOrBroken bool, durationMs int64) {
	w.mu.Lock()
	defer w.mu.Unlock()
	w.inFlight = 0
	if retiredOrBroken {
		return
	}
	w.sendDurationMs = append(w.sendDurationMs, durationMs)
	if failed {
		w.failures++
	} else {
		w.frames++
		w.bytes += int64(payloadBytes)
	}
}

func (w *controlSendWindow) take() record {
	w.mu.Lock()
	var oldestAgeMs int64
	if w.depth > 0 {
		oldestAgeMs = max(0, time.Now().UnixMilli()-w.oldestQueuedAtMs)
	}
	r := record{"event": "bridge_control_send_summary", "sample_window_ms": controlSampleWindow.Milliseconds(),
		"frames_sent": w.frames, "payload_bytes_sent": w.bytes, "send_failures": w.failures, "queue_clears": w.clears,
		"payload_bytes_per_second": int64(math.Round(float64(w.bytes) / controlSampleWindow.Seconds())),
		"queue_depth":              w.depth, "queued_bytes": w.queuedBytes, "in_flight": w.inFlight, "oldest_queued_age_ms": oldestAgeMs}
	w.frames, w.bytes, w.failures, w.clears = 0, 0, 0, 0
	ingress, waits, starts, durations := w.frameToEnqueueMs, w.queueWaitMs, w.startDelayMs, w.sendDurationMs
	w.frameToEnqueueMs, w.queueWaitMs, w.startDelayMs, w.sendDurationMs = nil, nil, nil, nil
	w.mu.Unlock() // Sort the completed window without holding up control dispatch.
	r["send_timeout_ms"] = controlSendTimeout().Milliseconds()
	r["binary_send_frame_observed_to_queue_enqueue_avg_ms"], r["binary_send_frame_observed_to_queue_enqueue_median_ms"],
		r["binary_send_frame_observed_to_queue_enqueue_p95_ms"], r["binary_send_frame_observed_to_queue_enqueue_max_ms"] = bulkDurationStats(ingress)
	r["queue_enqueue_to_queue_dequeue_avg_ms"], r["queue_enqueue_to_queue_dequeue_median_ms"],
		r["queue_enqueue_to_queue_dequeue_p95_ms"], r["queue_enqueue_to_queue_dequeue_max_ms"] = bulkDurationStats(waits)
	r["queue_dequeue_to_control_send_started_avg_ms"], r["queue_dequeue_to_control_send_started_median_ms"],
		r["queue_dequeue_to_control_send_started_p95_ms"], r["queue_dequeue_to_control_send_started_max_ms"] = bulkDurationStats(starts)
	avg, median, p95, maximum := bulkDurationStats(durations)
	r["control_send_started_to_control_send_resolved_avg_ms"], r["control_send_started_to_control_send_resolved_median_ms"] = avg, median
	r["control_send_started_to_control_send_resolved_p95_ms"], r["control_send_started_to_control_send_resolved_max_ms"] = p95, maximum
	r["send_p95_ms"], r["send_max_ms"] = p95, maximum
	return r
}

func (b *bridge) startControlSummaryMonitor() func() {
	return b.startSummaryMonitor(controlSampleWindow, func() record {
		if b.sdkName != "" {
			b.lockPublication()
			current := b.current
			b.unlockPublication()
			b.reportReceiveDrops(current)
		}
		return b.controlWindow.take()
	})
}

func (b *bridge) startSummaryMonitor(window time.Duration, take func() record) func() {
	tick := time.NewTicker(window)
	stop, done := make(chan struct{}), make(chan struct{})
	go func() {
		defer close(done)
		defer tick.Stop()
		for {
			select {
			case <-stop:
				return
			case <-tick.C:
				if err := b.emit(take()); err != nil {
					return // Protocol write failure wakes the stdin reader.
				}
			}
		}
	}()
	return sync.OnceFunc(func() { close(stop); <-done })
}

func controlSendTimeout() time.Duration {
	const fallback = 5 * time.Second
	raw, ok := os.LookupEnv("NLINK_NKN_CONTROL_SEND_TIMEOUT_MS")
	if !ok {
		return fallback
	}
	raw = trimJSWhitespace(raw)
	if raw == "" {
		return time.Second // Number("") is zero, then Node clamps to its minimum.
	}
	if strings.ContainsAny(raw, "_pP") {
		return fallback // Neither digit separators nor hexadecimal floats are JS numeric strings.
	}
	var ms float64
	if len(raw) > 2 && raw[0] == '0' && strings.ContainsRune("xXoObB", rune(raw[1])) {
		n, ok := new(big.Int).SetString(raw, 0)
		if !ok {
			return fallback
		}
		ms, _ = n.Float64()
	} else {
		var err error
		ms, err = strconv.ParseFloat(raw, 64)
		if err != nil {
			return fallback
		}
	}
	if math.IsNaN(ms) || math.IsInf(ms, 0) {
		return fallback
	}
	return time.Duration(max(1000, min(30000, ms))) * time.Millisecond
}

type controlSend struct {
	destination string
	payload     []byte
	queuedAtMs  int64
}

type controlQueue struct {
	mu           sync.Mutex // FIFO state only; a blocked stdout callback must not stop stdin queueing.
	active       bool       // A worker is settling a send or draining followers.
	waiting      []controlSend
	worker       sync.WaitGroup
	admission    chan struct{} // Guards synchronous SDK entry, not its asynchronous completion.
	retiring     atomic.Bool
	completing   atomic.Int64 // Includes timed-out SDK waits that still need lane Close.
	interrupting atomic.Bool  // Suppress callbacks from a forced old-lane Close.
}

func (q *controlQueue) retireAdmissions(window *controlSendWindow) bool {
	if q.admission == nil {
		return true // No control send has started.
	}
	// Retire, count and detach the waiting FIFO as one step relative to dequeue
	// and the summary tick. A send already removed from the FIFO is not a clear.
	q.mu.Lock()
	window.mu.Lock()
	q.retiring.Store(true)
	window.clears += int64(len(q.waiting))
	q.waiting = nil
	window.setFrontLocked(nil)
	window.queuedBytes = 0
	window.mu.Unlock()
	q.mu.Unlock()
	select {
	case q.admission <- struct{}{}:
		<-q.admission
		return true
	default:
	}
	select {
	case q.admission <- struct{}{}:
		<-q.admission
		return true
	case <-time.After(controlAdmissionGrace):
		return false // Interrupt the lane, then join its entry before replacing its owner.
	}
}

func (b *bridge) enqueueControl(s *session, dst string, payload []byte) error {
	observedMs := b.controlWindow.ingressNow().UnixMilli() // readSend has validated the complete frame.
	q := &s.control
	q.mu.Lock()
	enqueuedMs := b.controlWindow.ingressNow().UnixMilli()
	ingressMs := max(0, enqueuedMs-observedMs)
	if q.active {
		q.waiting = append(q.waiting, controlSend{destination: dst, payload: payload, queuedAtMs: enqueuedMs})
		b.controlWindow.enqueue(q.waiting, len(payload), ingressMs)
		q.mu.Unlock()
		return nil
	}
	q.active = true
	dequeuedMs := time.Now().UnixMilli()
	b.controlWindow.enqueue(nil, len(payload), ingressMs)
	if q.admission == nil {
		q.admission = make(chan struct{}, 1)
	}
	q.mu.Unlock()
	q.worker.Add(1)
	head := make(chan error, 1)
	go b.drainControl(s, controlSend{destination: dst, payload: payload}, dequeuedMs, head)
	select {
	case err := <-head:
		return err
	case <-b.out.failed:
		return b.out.failure()
	case <-time.After(controlAdmissionGrace):
		return nil // Still owned by the FIFO; not an acknowledgment or a retry.
	}
}

func (b *bridge) drainControl(s *session, item controlSend, dequeuedMs int64, head chan<- error) {
	q := &s.control
	defer q.worker.Done()
	handoff := func(err error) {
		if head != nil {
			head <- err
			head = nil
		}
	}
	defer func() { handoff(b.out.failure()) }()
	for {
		q.admission <- struct{}{}
		if q.retiring.Load() {
			<-q.admission
			b.controlWindow.finishSend(0, false, true, 0) // Dequeued but never admitted to the SDK.
			return
		}
		timeout := controlSendTimeout()
		startedAt := b.controlWindow.startSend(dequeuedMs)
		deadline := startedAt.Add(timeout)
		wait, err := s.lanes[0].BeginSend(item.destination, item.payload)
		hasWait := err == nil && wait != nil
		if hasWait {
			// Publish the completion phase before retirement can acquire the entry gate.
			q.completing.Add(1)
		}
		<-q.admission
		timedOut := false
		if hasWait {
			done := make(chan struct{})
			var result error
			var finishedAt time.Time
			q.worker.Add(1)
			go func() {
				defer q.worker.Done()
				result = wait()
				finishedAt = time.Now()
				close(done) // Publishes both fields, even if the FIFO has already timed out.
				q.completing.Add(-1)
			}()
			timer := time.NewTimer(time.Until(deadline))
			handoff(nil)
			select {
			case <-done:
			case <-timer.C:
			}
			timer.Stop()
			// Either signal can wake us when both are ready. Only a completion
			// observed strictly before the deadline can supply the SDK outcome.
			select {
			case <-done:
				timedOut = !finishedAt.Before(deadline)
				err = result
			default:
				timedOut = true
			}
		}
		retiredOrBroken := q.retiring.Load() || b.out.failure() != nil
		// The FIFO settles once, even if the SDK wait returns after a timeout.
		b.controlWindow.finishSend(len(item.payload), timedOut || err != nil, retiredOrBroken, max(0, time.Now().UnixMilli()-startedAt.UnixMilli()))
		if retiredOrBroken {
			return
		}
		if !timedOut && err == nil {
			b.recordTransportFrameSent()
		}
		var diagErr error
		if timedOut {
			diagErr = b.diagnostic("Control queue send failed: send_timeout_after_%dms\n", timeout.Milliseconds())
		} else if err != nil {
			diagErr = b.diagnostic("Binary frame failed: send rejected.\n")
		}
		if diagErr != nil {
			handoff(diagErr)
		}
		q.mu.Lock()
		if q.retiring.Load() || b.out.failure() != nil {
			q.mu.Unlock()
			return
		}
		if len(q.waiting) == 0 {
			q.active = false
			q.mu.Unlock()
			return
		}
		item = q.waiting[0]
		q.waiting[0] = controlSend{}
		q.waiting = q.waiting[1:]
		dequeuedMs = time.Now().UnixMilli()
		b.controlWindow.dispatch(q.waiting, len(item.payload), max(0, dequeuedMs-item.queuedAtMs))
		q.mu.Unlock()
		handoff(nil)
	}
}
