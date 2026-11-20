package stdio

import (
	"sync"
	"sync/atomic"
	"time"
)

// Preserve stdin order for prompt SDK entry, but never require a stuck BeginSend
// to return before stdin can dispatch reconnect or reconnect can call Close.
// This grace covers admission only, not delivery or asynchronous completion.
const controlAdmissionGrace = 100 * time.Millisecond

type controlSend struct {
	destination string
	payload     []byte
}

type controlQueue struct {
	mu           sync.Mutex // FIFO state only; a blocked stdout callback must not stop stdin queueing.
	active       bool       // A worker is settling a send or draining followers.
	waiting      []controlSend
	worker       sync.WaitGroup
	admission    chan struct{} // Guards synchronous SDK entry, not its asynchronous completion.
	retiring     atomic.Bool
	completing   atomic.Bool // A returned SDK wait may hold publication until lane Close.
	interrupting atomic.Bool // Suppress callbacks from a forced old-lane Close.
}

func (q *controlQueue) retireAdmissions() bool {
	if q.admission == nil {
		return true // No control send has started.
	}
	q.retiring.Store(true)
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
	q := &s.control
	q.mu.Lock()
	if q.active {
		q.waiting = append(q.waiting, controlSend{dst, payload})
		q.mu.Unlock()
		return nil
	}
	q.active = true
	if q.admission == nil {
		q.admission = make(chan struct{}, 1)
	}
	q.mu.Unlock()
	q.worker.Add(1)
	head := make(chan error, 1)
	go b.drainControl(s, controlSend{dst, payload}, head)
	select {
	case err := <-head:
		return err
	case <-b.out.failed:
		return b.out.failure()
	case <-time.After(controlAdmissionGrace):
		return nil // Still owned by the FIFO; not an acknowledgment or a retry.
	}
}

func (b *bridge) drainControl(s *session, item controlSend, head chan<- error) {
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
			return
		}
		wait, err := s.lanes[0].BeginSend(item.destination, item.payload)
		hasWait := err == nil && wait != nil
		if hasWait {
			// Publish the completion phase before retirement can acquire the entry gate.
			q.completing.Store(true)
		}
		<-q.admission
		if hasWait {
			handoff(nil)
			err = wait()
			q.completing.Store(false)
		}
		if q.retiring.Load() || b.out.failure() != nil {
			return
		}
		if err != nil {
			diagErr := b.diagnostic("Binary frame failed: send rejected.\n")
			if diagErr != nil {
				handoff(diagErr)
			}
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
		q.mu.Unlock()
		handoff(nil)
	}
}
