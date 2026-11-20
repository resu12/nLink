package stdio

import (
	"sync"
	"time"
)

const mediaSampleWindow = 2 * time.Second

// Process-wide diagnostics. Outcomes and drops reset each window; queue gauges do not.
type mediaSendWindow struct {
	mu                    sync.Mutex
	sent, failures, drops int64
	catchUp               bool
	depth                 int
	oldest                time.Time
	frameToEnqueueMs      []int64
	queueWaitMs           []int64
	startDelayMs          []int64
	sendDurationMs        []int64
}

func (w *mediaSendWindow) start(dequeuedMs int64) int64 {
	w.mu.Lock()
	defer w.mu.Unlock()
	startedMs := time.Now().UnixMilli()
	w.startDelayMs = append(w.startDelayMs, max(0, startedMs-dequeuedMs))
	return startedMs
}

func (w *mediaSendWindow) finish(err error, durationMs int64) {
	w.mu.Lock()
	defer w.mu.Unlock()
	w.sendDurationMs = append(w.sendDurationMs, durationMs)
	if err != nil {
		w.failures++
	} else {
		w.sent++
	}
}

// Called under publication. Only enqueue supplies ingress; only dispatch supplies queue wait.
func (w *mediaSendWindow) observeQueue(q *mediaQueue, dropped int, ingressMs, waitMs int64) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if ingressMs >= 0 {
		w.frameToEnqueueMs = append(w.frameToEnqueueMs, ingressMs)
	}
	if waitMs >= 0 {
		w.queueWaitMs = append(w.queueWaitMs, waitMs)
	}
	w.catchUp, w.depth = q.catchUp, len(q.waiting)
	w.drops += int64(dropped)
	if w.depth > 0 {
		w.oldest = q.waiting[0].queuedAt
	} else {
		w.oldest = time.Time{}
	}
}

func (w *mediaSendWindow) take() record {
	w.mu.Lock()
	var age int64
	if w.depth > 0 {
		age = max(0, time.Now().UnixMilli()-w.oldest.UnixMilli())
	}
	r := record{"event": "bridge_media_send_summary", "sample_window_ms": mediaSampleWindow.Milliseconds(),
		"frames_sent": w.sent, "send_failures": w.failures, "queue_drops": w.drops,
		"queue_mode": mediaQueueMode(w.catchUp), "queue_depth": w.depth, "oldest_queued_age_ms": age}
	w.sent, w.failures, w.drops = 0, 0, 0
	ingress, waits, starts, durations := w.frameToEnqueueMs, w.queueWaitMs, w.startDelayMs, w.sendDurationMs
	w.frameToEnqueueMs, w.queueWaitMs, w.startDelayMs, w.sendDurationMs = nil, nil, nil, nil
	w.mu.Unlock()
	r["binary_send_frame_observed_to_queue_enqueue_avg_ms"], r["binary_send_frame_observed_to_queue_enqueue_median_ms"],
		r["binary_send_frame_observed_to_queue_enqueue_p95_ms"], r["binary_send_frame_observed_to_queue_enqueue_max_ms"] = bulkDurationStats(ingress)
	r["queue_enqueue_to_queue_dequeue_avg_ms"], r["queue_enqueue_to_queue_dequeue_median_ms"],
		r["queue_enqueue_to_queue_dequeue_p95_ms"], r["queue_enqueue_to_queue_dequeue_max_ms"] = bulkDurationStats(waits)
	r["queue_dequeue_to_media_send_started_avg_ms"], r["queue_dequeue_to_media_send_started_median_ms"],
		r["queue_dequeue_to_media_send_started_p95_ms"], r["queue_dequeue_to_media_send_started_max_ms"] = bulkDurationStats(starts)
	r["media_send_started_to_media_send_resolved_avg_ms"], r["media_send_started_to_media_send_resolved_median_ms"],
		r["media_send_started_to_media_send_resolved_p95_ms"], r["media_send_started_to_media_send_resolved_max_ms"] = bulkDurationStats(durations)
	return r
}

type queuedSend struct {
	destination string
	payload     []byte
	queuedAt    time.Time
}

// Only waiting items count towards the limits. All queue transitions and
// their stdout observations are serialized by the publication gate.
type mediaQueue struct {
	waiting           []queuedSend
	bytes             int
	inFlight, catchUp bool
	generation        int64
	worker            sync.WaitGroup
}

func (q *mediaQueue) pop() queuedSend {
	item := q.waiting[0]
	q.waiting[0] = queuedSend{}
	q.waiting = q.waiting[1:]
	q.bytes -= len(item.payload)
	return item
}

func mediaQueueMode(catchUp bool) string {
	if catchUp {
		return "catch_up_only"
	}
	return "normal"
}

func (q *mediaQueue) snapshot(dropped int) record {
	var age int64
	if len(q.waiting) > 0 {
		age = time.Since(q.waiting[0].queuedAt).Milliseconds()
	}
	return record{"event": "screen_share_queue_state", "mode": mediaQueueMode(q.catchUp),
		"queueDepth": len(q.waiting), "queuedBytes": q.bytes, "inFlight": q.inFlight,
		"droppedSinceLast": dropped, "oldestQueuedAgeMs": age,
		"congested": len(q.waiting) >= 8 || q.bytes >= 128*1024 || age >= 250,
		"severe":    len(q.waiting) >= 16 || q.bytes >= 256*1024 || age >= 500}
}

func (b *bridge) mediaStateLocked(q *mediaQueue, dropped int) error {
	b.mediaWindow.observeQueue(q, dropped, -1, -1)
	return b.emitLocked(q.snapshot(dropped))
}

func (b *bridge) dequeueMediaForSendLocked(q *mediaQueue) (queuedSend, int64, error) {
	item := q.pop()
	q.inFlight = true
	dequeuedMs := time.Now().UnixMilli()
	b.mediaWindow.observeQueue(q, 0, -1, max(0, dequeuedMs-item.queuedAt.UnixMilli()))
	return item, dequeuedMs, b.emitLocked(q.snapshot(0))
}

func (b *bridge) setMediaPolicy(c command, catchUp bool, generation *int64, flush bool) error {
	b.lockPublication()
	defer b.unlockPublication()
	q := &mediaQueue{} // A subsequent connect starts with a fresh normal queue.
	if b.current != nil {
		q = &b.current.media
	}
	q.catchUp = catchUp
	if generation != nil {
		next := max(0, *generation)
		flush = flush || next != q.generation
		q.generation = next
	}
	dropped := 0
	if flush {
		dropped = len(q.waiting)
		q.waiting, q.bytes = nil, 0
	}
	if err := b.mediaStateLocked(q, dropped); err != nil {
		return err
	}
	return b.emitLocked(ack(c))
}

func (b *bridge) enqueueMedia(s *session, dst string, payload []byte) error {
	observedMs := time.Now().UnixMilli() // readSend has validated the complete binary frame.
	b.lockPublication()
	defer b.unlockPublication()
	if err := b.out.failure(); err != nil {
		return err
	}
	q := &s.media
	maxCount, maxBytes := 24, 384*1024
	if q.catchUp {
		maxCount, maxBytes = 4, 96*1024
	}
	for len(q.waiting) >= maxCount || q.bytes+len(payload) > maxBytes {
		q.pop() // A single validated frame (at most 64 KiB) always fits.
		if err := b.mediaStateLocked(q, 1); err != nil {
			return err
		}
	}
	enqueuedAt := time.Now()
	q.waiting = append(q.waiting, queuedSend{dst, payload, enqueuedAt})
	q.bytes += len(payload)
	b.mediaWindow.observeQueue(q, 0, max(0, enqueuedAt.UnixMilli()-observedMs), -1)
	if err := b.emitLocked(q.snapshot(0)); err != nil || q.inFlight {
		return err
	}
	item, dequeuedMs, err := b.dequeueMediaForSendLocked(q)
	if err != nil {
		return err
	}
	q.worker.Add(1)
	go b.drainMedia(s, item, dequeuedMs)
	return nil
}

func (b *bridge) drainMedia(s *session, item queuedSend, dequeuedMs int64) {
	q := &s.media
	defer q.worker.Done()
	for {
		startedMs := b.mediaWindow.start(dequeuedMs)
		sendErr := awaitSend(s.lanes[1].BeginSend(item.destination, item.payload)) // May block or call back inline.
		b.mediaWindow.finish(sendErr, max(0, time.Now().UnixMilli()-startedMs))
		if sendErr == nil {
			b.recordTransportFrameSent()
		}
		b.lockPublication()
		if b.current != s || b.out.failure() != nil {
			b.unlockPublication()
			return
		}
		if sendErr != nil {
			b.unlockPublication()
			_ = b.diagnostic("ScreenShare queue send failed: send rejected.\n")
			b.lockPublication()
			if b.current != s || b.out.failure() != nil {
				b.unlockPublication()
				return
			}
		}
		q.inFlight = false
		if err := b.mediaStateLocked(q, 0); err != nil || len(q.waiting) == 0 {
			b.unlockPublication()
			return
		}
		var err error
		item, dequeuedMs, err = b.dequeueMediaForSendLocked(q)
		b.unlockPublication()
		if err != nil {
			return
		}
	}
}
