package stdio

import (
	"sync"
	"time"
)

// One fanout send slot. Unlike media, congestion is not an eviction policy.
type bulkQueue struct {
	waiting       []queuedSend
	bytes         int
	inFlight      int
	inFlightBytes int
	stop          chan struct{}
	workers       sync.WaitGroup
}

func (q *bulkQueue) snapshot(cleared int) record {
	var age int64
	depth := len(q.waiting)
	if depth > 0 {
		age = time.Since(q.waiting[0].queuedAt).Milliseconds()
	}
	return record{"event": "bulk_queue_state", "queueDepth": depth, "queuedBytes": q.bytes,
		"oldestQueuedAgeMs": age, "inFlight": q.inFlight, "inFlightBytes": q.inFlightBytes,
		"configuredConcurrency": 1, "effectiveConcurrency": 1, "clearedSinceLast": cleared,
		"transientNotReady": false, "transientNotReadyRemainingMs": 0,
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

func (b *bridge) enableBulkQueue(s *session, c command) error {
	b.lockPublication()
	defer b.unlockPublication()
	if s.bulk == nil {
		s.bulk = &bulkQueue{stop: make(chan struct{})}
		s.bulk.workers.Add(1)
		go b.sampleBulkAge(s)
	}
	if err := b.emitLocked(s.bulk.snapshot(0)); err != nil {
		return err
	}
	return b.emitLocked(ack(c))
}

// A stalled SDK send may leave no enqueue/dequeue transitions to report age.
func (b *bridge) sampleBulkAge(s *session) {
	q := s.bulk
	defer q.workers.Done()
	tick := time.NewTicker(2 * time.Second) // Node's bulk observation interval.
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
			b.unlockPublication()
		}
	}
}

func (q *bulkQueue) beginSend() queuedSend {
	item := q.waiting[0]
	q.waiting[0] = queuedSend{}
	q.waiting = q.waiting[1:]
	q.bytes -= len(item.payload)
	q.inFlight, q.inFlightBytes = 1, len(item.payload)
	return item
}

func (b *bridge) enqueueBulk(s *session, dst string, payload []byte) error {
	b.lockPublication()
	defer b.unlockPublication()
	q := s.bulk
	q.waiting = append(q.waiting, queuedSend{dst, payload, time.Now()})
	q.bytes += len(payload)
	if err := b.emitLocked(q.snapshot(0)); err != nil || q.inFlight != 0 {
		return err
	}
	item := q.beginSend()
	if err := b.emitLocked(q.snapshot(0)); err != nil {
		return err
	}
	q.workers.Add(1)
	go b.drainBulk(s, item)
	return nil
}

func (b *bridge) drainBulk(s *session, item queuedSend) {
	q := s.bulk
	defer q.workers.Done()
	for {
		sendErr := s.lanes[2].Send(item.destination, item.payload)
		b.lockPublication()
		if b.current != s || b.out.failure() != nil {
			b.unlockPublication()
			return
		}
		if sendErr != nil {
			b.unlockPublication()
			_ = b.diagnostic("Bulk queue send failed: send rejected.\n")
			b.lockPublication()
			if b.current != s || b.out.failure() != nil {
				b.unlockPublication()
				return
			}
		}
		q.inFlight, q.inFlightBytes = 0, 0
		if err := b.emitLocked(q.snapshot(0)); err != nil || len(q.waiting) == 0 {
			b.unlockPublication()
			return
		}
		item = q.beginSend()
		err := b.emitLocked(q.snapshot(0))
		b.unlockPublication()
		if err != nil {
			return
		}
	}
}
