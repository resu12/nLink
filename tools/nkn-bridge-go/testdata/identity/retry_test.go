package identity

import (
	"bytes"
	"testing"
	"testing/synctest"

	"github.com/gorilla/websocket"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn-sdk-go/payloads"
)

// Hold B at the consumer of the target queue so C fills its only slot.
// For drain loss, stdout already holds A and B/C fill the two drain slots.
func forceDrop(t *testing.T, lane *drainLane, packet func(byte) []byte, pattern drainPattern) []byte {
	t.Helper()
	inner, outer := lane.mc.GetDefaultClient().OnMessage, lane.mc.OnMessage
	release := make(chan struct{})
	observe := lane.observe
	defer func() {
		close(release)
		synctest.Wait()
		outer.Callback = nil
		lane.observe = observe
	}()

	var want [3]int
	switch pattern {
	case retryInner:
		// Stop MultiClient inside B's callback, before it can read C.
		outer.Callback = receiveGate(func(msg *nkn.Message) {
			<-release
			outer.C <- msg
		})
		want = [3]int{1, 0, 0}
	case retryMulti:
		lane.observe = func(msg *nkn.Message) {
			<-release
			observe(msg)
		}
		want = [3]int{0, 1, 0}
	case retryDrain:
		want = [3]int{0, 0, 2}
	}
	write := func(frame []byte) {
		t.Helper()
		if err := lane.ws.WriteMessage(websocket.BinaryMessage, frame); err != nil {
			t.Fatal(err)
		}
		synctest.Wait()
	}
	write(packet('B'))
	write(packet('C'))
	depths := func() [3]int { return [3]int{len(inner.C), len(outer.C), len(lane.queue)} }
	if got := depths(); got != want || lane.overflow.count != 0 {
		t.Fatalf("before D: depths=%v want %v, overflow=%d", got, want, lane.overflow.count)
	}
	d := packet('D')
	write(d)
	if got := depths(); got != want {
		t.Fatalf("D changed queue depths: got %v want %v", got, want)
	}
	return d
}

// Replay the identical encrypted packet only after stdout has delivered ABC.
// Observe decryption before the real MultiClient deduplicator: silence alone
// cannot distinguish suppression from a retry that never reached the SDK.
func checkRetry(t *testing.T, lane *drainLane, frame []byte, pattern drainPattern, src string, data []byte, out *heldStdout, wantFrame []byte) {
	t.Helper()
	inner := lane.mc.GetDefaultClient().OnMessage
	var decrypted, received []*nkn.Message
	inner.Callback = receiveGate(func(msg *nkn.Message) {
		decrypted = append(decrypted, msg)
		inner.C <- msg
	})
	lane.observe = func(msg *nkn.Message) { received = append(received, msg) }
	defer func() {
		inner.Callback = nil
		lane.observe = nil
	}()
	if err := lane.ws.WriteMessage(websocket.BinaryMessage, frame); err != nil {
		t.Fatal(err)
	}
	synctest.Wait()
	if len(decrypted) != 1 || len(inner.C) != 0 || len(lane.mc.OnMessage.C) != 0 || len(lane.queue) != 0 {
		t.Fatalf("expected one decrypted retry and empty queues, decrypted=%d", len(decrypted))
	}
	want := &payloads.Payload{
		MessageId: []byte{0, 0, 0, 0, 0, 0, 0, 'D'}, NoReply: true, Data: append(bytes.Clone(data), 'D'),
	}
	checkMessage(t, decrypted[0], src, want)
	if pattern == retryInner {
		if len(received) != 1 || !bytes.Equal(out.Bytes(), wantFrame) {
			t.Fatal("expected exactly one D at drain and stdout after inner loss")
		}
		checkMessage(t, received[0], src, want)
	} else if len(received) != 0 || out.Len() != 0 {
		t.Fatal("cached D was not suppressed before the drain")
	}
	t.Logf("D retry: decrypted=1 delivered=%d", len(received))
}
