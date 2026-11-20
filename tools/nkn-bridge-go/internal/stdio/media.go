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
}

func (w *mediaSendWindow) finish(err error) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if err != nil {
		w.failures++
	} else {
		w.sent++
	}
}

// Called under publication, where the queue mutation and its drop count are known.
func (w *mediaSendWindow) observeQueue(q *mediaQueue, dropped int) {
	w.mu.Lock()
	defer w.mu.Unlock()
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
	defer w.mu.Unlock()
	var age int64
	if w.depth > 0 {
		age = max(0, time.Now().UnixMilli()-w.oldest.UnixMilli())
	}
	r := record{"event": "bridge_media_send_summary", "sample_window_ms": mediaSampleWindow.Milliseconds(),
		"frames_sent": w.sent, "send_failures": w.failures, "queue_drops": w.drops,
		"queue_mode": mediaQueueMode(w.catchUp), "queue_depth": w.depth, "oldest_queued_age_ms": age}
	w.sent, w.failures, w.drops = 0, 0, 0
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
	b.mediaWindow.observeQueue(q, dropped)
	return b.emitLocked(q.snapshot(dropped))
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
	q.waiting = append(q.waiting, queuedSend{dst, payload, time.Now()})
	q.bytes += len(payload)
	if err := b.mediaStateLocked(q, 0); err != nil || q.inFlight {
		return err
	}
	item := q.pop()
	q.inFlight = true
	if err := b.mediaStateLocked(q, 0); err != nil {
		return err
	}
	q.worker.Add(1)
	go b.drainMedia(s, item)
	return nil
}

func (b *bridge) drainMedia(s *session, item queuedSend) {
	q := &s.media
	defer q.worker.Done()
	for {
		sendErr := awaitSend(s.lanes[1].BeginSend(item.destination, item.payload)) // May block or call back inline.
		b.mediaWindow.finish(sendErr)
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
		item = q.pop()
		q.inFlight = true
		err := b.mediaStateLocked(q, 0)
		b.unlockPublication()
		if err != nil {
			return
		}
	}
}
