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
	before := lane.overflow
	write(packet('B'))
	write(packet('C'))
	depths := func() [3]int { return [3]int{len(inner.C), len(outer.C), len(lane.queue)} }
	if got := depths(); got != want || lane.overflow != before {
		t.Fatalf("before D: depths=%v want %v, overflow=%d", got, want, lane.overflow.count)
	}
	d := packet('D')
	write(d)
	if got := depths(); got != want {
		t.Fatalf("D changed queue depths: got %v want %v", got, want)
	}
	return d
}

func checkD(t *testing.T, lane *drainLane, frame []byte, id byte, src string, data []byte, out *heldStdout, wantFrame []byte) {
	t.Helper()
	want := &payloads.Payload{
		MessageId: []byte{0, 0, 0, 0, 0, 0, 0, id}, NoReply: true, Data: append(bytes.Clone(data), 'D'),
	}
	checkRetryDelivery(t, lane, frame, src, want, out, wantFrame)
}

// A nil wantFrame requires suppression. Verify the ID and bytes after
// decryption so a missing input cannot masquerade as deduplication.
func checkRetryDelivery(t *testing.T, lane *drainLane, frame []byte, src string, want *payloads.Payload, out *heldStdout, wantFrame []byte) []byte {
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
		t.Fatalf("ID=%x: expected one decryption and empty queues, decrypted=%d", want.MessageId, len(decrypted))
	}
	checkMessage(t, decrypted[0], src, want)
	if wantFrame != nil {
		if len(received) != 1 || !bytes.Equal(out.Bytes(), wantFrame) {
			t.Fatalf("ID=%x: expected exactly one matching delivery at drain and stdout", want.MessageId)
		}
		checkMessage(t, received[0], src, want)
	} else if len(received) != 0 || out.Len() != 0 {
		t.Fatalf("ID=%x: cached ID was not suppressed before the drain", want.MessageId)
	}
	t.Logf("ID=%x: decrypted=1 delivered=%d", want.MessageId, len(received))
	delivered := bytes.Clone(out.Bytes())
	out.Reset()
	return delivered
}
