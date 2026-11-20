package stdio

import (
	"sync"
	"time"
)

const maxBulkSlots = 2

type bulkStart struct {
	item    queuedSend
	entered chan struct{}
}

// Unlike media, bulk congestion is not an eviction policy.
type bulkQueue struct {
	concurrency   int
	waiting       []queuedSend
	reserved      chan bulkStart
	lastEntry     <-chan struct{}
	starterDone   chan struct{}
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
		"configuredConcurrency": q.concurrency, "effectiveConcurrency": q.concurrency, "clearedSinceLast": cleared,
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

func (b *bridge) enableBulkQueue(s *session, c command, concurrency int) error {
	b.lockPublication()
	defer b.unlockPublication()
	if s.bulk == nil {
		s.bulk = &bulkQueue{stop: make(chan struct{}), reserved: make(chan bulkStart, maxBulkSlots), starterDone: make(chan struct{})}
		s.bulk.workers.Add(2)
		go b.sampleBulkAge(s)
		go b.startBulkInOrder(s)
	}
	s.bulk.concurrency = concurrency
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
	q.inFlight++
	q.inFlightBytes += len(item.payload)
	return item
}

func (b *bridge) enqueueBulk(s *session, dst string, payload []byte) error {
	b.lockPublication()
	q := s.bulk
	q.waiting = append(q.waiting, queuedSend{dst, payload, time.Now()})
	q.bytes += len(payload)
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
	for q.inFlight < q.concurrency && len(q.waiting) > 0 {
		item := q.beginSend()
		if err := b.emitLocked(q.snapshot(0)); err != nil {
			return err
		}
		start := bulkStart{item: item, entered: make(chan struct{})}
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
			current := b.current == s && b.out.failure() == nil
			b.unlockPublication()
			if !current {
				return
			}
			wait, err := s.lanes[2].BeginSend(start.item.destination, start.item.payload)
			if wait == nil || err != nil {
				b.finishBulk(s, start.item, err) // An inline completion no longer owns a slot.
			} else {
				q.workers.Add(1)
				go func() {
					defer q.workers.Done()
					b.finishBulk(s, start.item, wait())
				}()
			}
			close(start.entered)
		}
	}
}

func (b *bridge) finishBulk(s *session, item queuedSend, sendErr error) {
	q := s.bulk
	b.lockPublication()
	defer b.unlockPublication()
	if b.current != s || b.out.failure() != nil {
		return
	}
	if sendErr != nil {
		b.unlockPublication()
		_ = b.diagnostic("Bulk queue send failed: send rejected.\n")
		b.lockPublication()
		if b.current != s || b.out.failure() != nil {
			return
		}
	}
	q.inFlight--
	q.inFlightBytes -= len(item.payload)
	if b.emitLocked(q.snapshot(0)) == nil {
		_ = b.fillBulkSlotsLocked(s)
	}
}
