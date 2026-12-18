package stdio

import (
	"bytes"
	"errors"
	"io"
	"time"
)

const (
	stdinChunkSize = 64 * 1024
	// A stuck SDK must not turn further stdin writes into an unbounded queue.
	maxHeldSendInput = 1024 * 1024
)

type inputChunk struct {
	data []byte
	err  error
}

type fixtureTLSFallback struct {
	timer *time.Timer
	start func() error
}

// All state except the scratch read is owned by Run. At most one raw read is
// outstanding. No command is parsed ahead of the pending send.
type sendInput struct {
	source  io.ReadCloser
	pending chan inputChunk
	scratch []byte
	queued  []inputChunk
	size    int

	tlsFallback *fixtureTLSFallback
}

func (s *sendInput) fallbackDeadline() <-chan time.Time {
	if s == nil || s.tlsFallback == nil {
		return nil
	}
	return s.tlsFallback.timer.C
}

// Both stdin and a pending JSON send service this timer on the command loop.
func (s *sendInput) startTLSFallback() error {
	f := s.tlsFallback
	s.tlsFallback = nil
	return f.start()
}

func (s *sendInput) watch() <-chan inputChunk {
	if s == nil { // Direct dispatch without a child pipe.
		return nil
	}
	if s.pending == nil {
		if s.scratch == nil {
			s.scratch = make([]byte, stdinChunkSize)
		}
		ch := make(chan inputChunk, 1)
		s.pending = ch
		go func() {
			n, err := s.source.Read(s.scratch)
			ch <- inputChunk{s.scratch[:n], err}
		}()
	}
	return s.pending
}

func (s *sendInput) retain(c inputChunk) error {
	s.pending = nil
	if c.err != nil {
		return c.err
	}
	if len(c.data) != 0 {
		if s.size+len(c.data) > maxHeldSendInput {
			return errors.New("stdin backlog exceeded while waiting for send")
		}
		s.queued = append(s.queued, inputChunk{data: bytes.Clone(c.data)})
		s.size += len(c.data)
	}
	return nil
}

func (s *sendInput) Read(p []byte) (int, error) {
	if len(s.queued) == 0 {
		var c inputChunk
		if deadline := s.fallbackDeadline(); deadline != nil {
			// A partial frame can be waiting for more bytes at the deadline.
			// Keep the same outstanding read across the single fixture retry.
			select {
			case c = <-s.watch():
			case <-deadline:
				if err := s.startTLSFallback(); err != nil {
					return 0, err
				}
				c = <-s.pending
			}
		} else if s.pending != nil {
			c = <-s.pending
		} else {
			return s.source.Read(p)
		}
		s.pending = nil
		// Run can start another watch before this chunk has fully drained.
		n := copy(p, c.data)
		if n == len(c.data) {
			return n, c.err
		}
		s.queued = append(s.queued, inputChunk{bytes.Clone(c.data[n:]), c.err})
		s.size += len(c.data) - n
		return n, nil
	}
	c := &s.queued[0]
	n := copy(p, c.data)
	s.size -= n
	c.data = c.data[n:]
	if len(c.data) != 0 {
		return n, nil
	}
	err := c.err
	*c = inputChunk{}
	s.queued = s.queued[1:]
	return n, err
}

// Snapshot available lookahead without starting or waiting for a read. For
// oversized JSON, stop at the first LF; for a bad binary header, drop it all.
func (s *sendInput) discardBuffered(throughLF bool) {
	if s == nil {
		return
	}
	select {
	case c := <-s.pending:
		s.pending = nil
		s.scratch = nil // The queue owns these bytes if a suffix survives.
		s.queued = append(s.queued, c)
		s.size += len(c.data)
	default:
	}
	for len(s.queued) != 0 {
		c := &s.queued[0]
		end := -1
		if throughLF {
			end = bytes.IndexByte(c.data, '\n')
		}
		n := len(c.data)
		if end >= 0 {
			n = end + 1
		}
		s.size -= n
		c.data = c.data[n:]
		if len(c.data) != 0 {
			return // Same read, next record.
		}
		if c.err != nil {
			s.queued = []inputChunk{{err: c.err}}
			s.size = 0
			return
		}
		*c = inputChunk{}
		s.queued = s.queued[1:]
		if end >= 0 {
			return // LF was the last byte of this chunk; keep later chunks.
		}
	}
}

func (s *sendInput) join() {
	if s.pending != nil {
		_ = s.source.Close()
		<-s.pending
	}
}
