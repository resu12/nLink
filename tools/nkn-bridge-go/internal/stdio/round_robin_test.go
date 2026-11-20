package stdio

import (
	"bytes"
	"encoding/json"
	"fmt"
	"io"
	"slices"
	"testing"
	"testing/synctest"
)

func TestUnsupportedBulkPoliciesLeaveFanoutIntact(t *testing.T) {
	var out bytes.Buffer
	b := newBridge(&out, bufferSink{new(bytes.Buffer)}, func(string) Lane { return &recordingLane{} })
	requireOK(t, b.connect(command{Identifier: "no-subclients"}))
	defer b.closeSession()
	_, err := b.dispatch([]byte(`{"cmd":"setBulkSendPolicy","mode":"fanout","concurrency":2}`))
	requireOK(t, err)
	for _, policy := range []string{
		`{"cmd":"setBulkSendPolicy","id":"bad","mode":"fanout","concurrency":4}`,
		`{"cmd":"setBulkSendPolicy","id":"bad","mode":"single","concurrency":0}`,
		`{"cmd":"setBulkSendPolicy","id":"bad","mode":"single","concurrency":9}`,
		`{"cmd":"setBulkSendPolicy","id":"bad","mode":"round_robin","concurrency":2}`,
		`{"cmd":"setBulkSendPolicy","id":"bad","mode":"round_robin","concurrency":4}`, // Lane lacks the selected-send API.
		`{"cmd":"setBulkSendPolicy","id":"bad","mode":"round_robin","concurrency":6}`,
		`{"cmd":"setBulkSendPolicy","id":"bad","mode":"round_robin","concurrency":8}`,
	} {
		out.Reset()
		_, err = b.dispatch([]byte(policy))
		requireOK(t, err)
		var reply record
		requireOK(t, json.Unmarshal(out.Bytes(), &reply))
		if reply["event"] != "error" || reply["id"] != "bad" || b.current.bulk.concurrency != 2 || b.current.bulk.selection != nil {
			t.Fatalf("policy changed after rejection: %s => %v", policy, reply)
		}
	}
}

type heldSubclients struct {
	recordingLane
	ids, selected []string
	release       chan struct{}
}

func (l *heldSubclients) ReadyClientIDs() []string { return l.ids }

func (l *heldSubclients) BeginDirectSend(dst string, p []byte, noReply bool) (func() error, error) {
	return l.BeginSend(dst, p)
}

func (l *heldSubclients) BeginSendWithClient(id, dst string, p []byte, noReply bool, messageID []byte) (func() error, error) {
	l.selected = append(l.selected, id)
	return func() error { <-l.release; return nil }, nil
}

func TestRoundRobinFourHeldSlotsAndPolicyCursorReset(t *testing.T) {
	checkRoundRobinHeldSlots(t, []string{"", "\U00010000", "\ue000", ""}, true)
}

func TestRoundRobinSixHeldSlotsRefillAfterOneCompletion(t *testing.T) {
	checkRoundRobinHeldSlots(t, []string{"", "\U00010000", "\ue000", "", "\U00010000", "\ue000"}, true)
}

func TestRoundRobinEightHeldSlotsQueueNinthUntilOneCompletion(t *testing.T) {
	checkRoundRobinHeldSlots(t, []string{"", "\U00010000", "\ue000", "", "\U00010000", "\ue000", "", "\U00010000"}, false)
}

func checkRoundRobinHeldSlots(t *testing.T, want []string, resetCursor bool) {
	t.Helper()
	slots := len(want)
	synctest.Test(t, func(t *testing.T) {
		// The supplementary character sorts before U+E000 by Node's UTF-16 ordering.
		ids := []string{"\ue000", "", "\U00010000"}
		lane := &heldSubclients{ids: slices.Clone(ids), release: make(chan struct{}, 1)}
		lane.onClose = func() { close(lane.release) }
		b := newBridge(io.Discard, bufferSink{new(bytes.Buffer)}, func(id string) Lane {
			if id == "rr-bulk" {
				return lane
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "rr"}))
		defer b.closeSession()
		policy := []byte(fmt.Sprintf(`{"cmd":"setBulkSendPolicy","mode":"round_robin","concurrency":%d}`, slots))
		_, err := b.dispatch(policy)
		requireOK(t, err)
		for i := range slots + 1 {
			requireOK(t, b.enqueueBulk(b.current, "dst", []byte{byte(i)}))
		}
		synctest.Wait()
		q := b.current.bulk
		if !slices.Equal(lane.selected, want) || q.inFlight != slots || len(q.waiting) != 1 ||
			!bytes.Equal(q.waiting[0].payload, []byte{byte(slots)}) || q.counts.roundRobin != 0 {
			t.Fatalf("before completion: selected=%q inFlight=%d queued=%d counts=%+v", lane.selected, q.inFlight, len(q.waiting), q.counts)
		}
		nextID := want[slots%len(ids)]
		if resetCursor {
			_, err = b.dispatch(policy) // Reset the cursor, not the queue or its pending sends.
			requireOK(t, err)
			nextID = want[0]
		}
		lane.release <- struct{}{}
		synctest.Wait()
		if !slices.Equal(lane.selected, append(want, nextID)) || !slices.Equal(lane.ids, ids) || q.inFlight != slots ||
			len(q.waiting) != 0 || q.counts != (bulkSendCounts{enqueued: slots + 1, roundRobin: 1, payloadBytesEnqueued: int64(slots + 1), payloadBytesSent: 1}) {
			t.Fatalf("after refill: selected=%q SDK ids=%q inFlight=%d queued=%d counts=%+v", lane.selected, lane.ids, q.inFlight, len(q.waiting), q.counts)
		}
	})
}

func TestRedundant2WaitsForBothResultsAndUsesOneSlot(t *testing.T) {
	checkRedundant2WaitsForBothResults(t, false)
}

func TestConnectRedundant2WaitsForBothResultsAndUsesOneSlot(t *testing.T) {
	checkRedundant2WaitsForBothResults(t, true)
}

func checkRedundant2WaitsForBothResults(t *testing.T, fromEnvironment bool) {
	t.Helper()
	synctest.Test(t, func(t *testing.T) {
		lane := &heldSubclients{ids: []string{"c", "a", "b"}, release: make(chan struct{}, 1)}
		lane.onClose = func() { close(lane.release) }
		b := newBridge(io.Discard, bufferSink{io.Discard}, func(id string) Lane {
			if id == "pair-bulk" {
				return lane
			}
			return &recordingLane{}
		})
		defer b.closeSession()
		if fromEnvironment {
			t.Setenv("NLINK_NKN_BULK_SEND_MODE", "redundant2")
			_, err := b.dispatch([]byte(`{"cmd":"connect","identifier":"pair","bulkSendConcurrency":1}`))
			requireOK(t, err)
		} else {
			t.Setenv("NLINK_NKN_BULK_SEND_MODE", "")
			requireOK(t, b.connect(command{Identifier: "pair"}))
			_, err := b.dispatch([]byte(`{"cmd":"setBulkSendPolicy","mode":"redundant2","concurrency":1}`))
			requireOK(t, err)
		}
		requireOK(t, b.enqueueBulk(b.current, "pair", []byte{1, 2}))
		requireOK(t, b.enqueueBulk(b.current, "follower", []byte{3}))
		q := b.current.bulk
		checkHeld := func() {
			t.Helper()
			synctest.Wait()
			if !slices.Equal(lane.selected, []string{"a", "b"}) || q.inFlight != 1 || len(q.waiting) != 1 ||
				q.counts != (bulkSendCounts{enqueued: 2, payloadBytesEnqueued: 3}) {
				t.Fatalf("pair did not retain its slot: selected=%q inFlight=%d queued=%d counts=%+v", lane.selected, q.inFlight, len(q.waiting), q.counts)
			}
		}
		checkHeld() // Both entered before either result was available.
		lane.release <- struct{}{}
		checkHeld() // The first success alone cannot complete the frame.
		lane.ids = []string{"only"}
		lane.release <- struct{}{}
		synctest.Wait()
		if !slices.Equal(lane.selected, []string{"a", "b", "only"}) || q.counts.redundant2 != 1 || q.counts.payloadBytesSent != 2 {
			t.Fatalf("wrong refill after pair settled: selected=%q counts=%+v", lane.selected, q.counts)
		}
		lane.release <- struct{}{}
		synctest.Wait()
		if q.inFlight != 0 || len(q.waiting) != 0 || q.counts != (bulkSendCounts{
			enqueued: 2, redundant2: 2, payloadBytesEnqueued: 3, payloadBytesSent: 3,
		}) {
			t.Fatalf("wrong final frame totals: %+v", q.counts)
		}
	})
}

type gatedRejectionLane struct {
	recordingLane
	calls                    chan string
	reject, resolve, stopped chan struct{}
}

func (l *gatedRejectionLane) ReadyClientIDs() []string { return []string{"b", "", "a"} }

func (l *gatedRejectionLane) BeginSendWithClient(id, dst string, p []byte, noReply bool, messageID []byte) (func() error, error) {
	l.calls <- dst + ":" + id
	if dst == "first" && id != "" {
		return nil, ErrBulkNotReady // Inline rejection of the remaining subclients.
	}
	return func() error {
		if dst == "first" {
			select {
			case <-l.reject:
			case <-l.stopped:
			}
		} else {
			<-l.stopped
		}
		return ErrBulkNotReady // Delayed rejection of the first choice.
	}, nil
}

func (l *gatedRejectionLane) BeginDirectSend(dst string, p []byte, noReply bool) (func() error, error) {
	l.calls <- dst + ":fanout"
	return func() error {
		select {
		case <-l.resolve:
			return nil
		case <-l.stopped:
			return io.ErrClosedPipe
		}
	}, nil
}

func TestRoundRobinRejectedChoicesAndPendingFanoutKeepOneSlot(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		l := &gatedRejectionLane{calls: make(chan string, 32), reject: make(chan struct{}), resolve: make(chan struct{}), stopped: make(chan struct{})}
		l.onClose = func() { close(l.stopped) }
		b := newBridge(io.Discard, bufferSink{new(bytes.Buffer)}, func(id string) Lane {
			if id == "gated-bulk" {
				return l
			}
			return &recordingLane{}
		})
		requireOK(t, b.connect(command{Identifier: "gated"}))
		defer b.closeSession()
		_, err := b.dispatch([]byte(`{"cmd":"setBulkSendPolicy","mode":"round_robin","concurrency":4}`))
		requireOK(t, err)
		checkCalls := func(want ...string) {
			t.Helper()
			synctest.Wait()
			var got []string
			for len(l.calls) > 0 {
				got = append(got, <-l.calls)
			}
			if !slices.Equal(got, want) {
				t.Fatalf("SDK calls: got %q, want %q", got, want)
			}
		}
		for _, dst := range []string{"first", "second", "third", "fourth", "fifth"} {
			requireOK(t, b.enqueueBulk(b.current, dst, []byte{10, 255}))
		}
		checkCalls("first:", "second:a", "third:b", "fourth:")
		close(l.reject)
		checkCalls("first:a", "first:b", "first:fanout")
		q := b.current.bulk
		if q.inFlight != 4 || len(q.waiting) != 1 || q.counts != (bulkSendCounts{enqueued: 5, fallback: 1, payloadBytesEnqueued: 10}) {
			t.Fatalf("pending fanout: inFlight=%d queued=%d counts=%+v", q.inFlight, len(q.waiting), q.counts)
		}
		close(l.resolve)
		checkCalls("fifth:a") // Neither the rejected choices nor fanout advanced the cursor.
		if q.inFlight != 4 || len(q.waiting) != 0 || q.counts != (bulkSendCounts{enqueued: 5, fallback: 1, fanout: 1, payloadBytesEnqueued: 10, payloadBytesSent: 2}) {
			t.Fatalf("after fanout: inFlight=%d queued=%d counts=%+v", q.inFlight, len(q.waiting), q.counts)
		}
		requireOK(t, b.closeSession()) // Four pending SDK rejections must not enter another subclient or fanout.
		checkCalls()
	})
}
