package identity

import (
	"bytes"
	"encoding/binary"
	"io"
	"log"
	"reflect"
	"testing"
	"testing/synctest"

	nkn "github.com/nknorg/nkn-sdk-go"
)

func writeBurst(t *testing.T, lane *drainLane, packet func(byte) []byte) {
	t.Helper()
	// Three complete unmasked server WebSocket frames in one net.Pipe write.
	// Separate WriteMessage calls would rendezvous with the SDK between frames.
	var wire []byte
	for tag := byte('B'); tag <= 'D'; tag++ {
		p := packet(tag)
		if len(p) < 126 || len(p) > 65535 {
			t.Fatal("expected a 16-bit WebSocket payload length")
		}
		wire = append(wire, 0x82, 126)
		wire = binary.BigEndian.AppendUint16(wire, uint16(len(p)))
		wire = append(wire, p...)
	}
	if n, err := lane.ws.UnderlyingConn().Write(wire); err != nil || n != len(wire) {
		t.Fatalf("burst write: %d/%d bytes, err=%v", n, len(wire), err)
	}
}

// The unpaced burst can lose D at any of the three boundaries. The retry
// cases force each boundary separately but must pass the same loss checks.
func checkBurst(t *testing.T, lane *drainLane, src string, data []byte, packet func(byte) []byte, pattern drainPattern) (drainOverflow, []byte) {
	t.Helper()
	inner, outer := lane.mc.GetDefaultClient().OnMessage, lane.mc.OnMessage
	if inner.Callback != nil || outer.Callback != nil {
		t.Fatal("expected native SDK receive queues")
	}
	var read []byte
	lane.observe = func(msg *nkn.Message) {
		tag := byte('B' + len(read))
		if len(read) >= 3 || !msg.Encrypted || !msg.NoReply || msg.Type != nkn.BinaryType ||
			msg.Src != src || !bytes.Equal(msg.MessageID, []byte{0, 0, 0, 0, 0, 0, 0, tag}) ||
			!bytes.Equal(msg.Data, append(bytes.Clone(data), tag)) {
			t.Error("unexpected, repeated or altered burst message at drain")
			return
		}
		read = append(read, tag)
	}
	defer func() { lane.observe = nil }()

	// v1.4.8 logs the same warning on either full channel. Scope observation
	// to this nonparallel case. The queue under pressure is always native.
	var warnings bytes.Buffer
	defer log.SetOutput(log.Writer())
	log.SetOutput(io.MultiWriter(log.Writer(), &warnings))
	var retry []byte
	if pattern == burstBCD {
		writeBurst(t, lane, packet)
	} else {
		retry = forceDrop(t, lane, packet, pattern)
	}
	synctest.Wait()
	if len(inner.C) != 0 || len(outer.C) != 0 {
		t.Fatal("SDK backlog after burst")
	}

	// MultiClient caches after taking from the inner queue, before trying
	// the outer one. Inspect only at quiescence, with cache cleanup disabled.
	cache := reflect.ValueOf(lane.mc).Elem().FieldByName("msgCache").Elem().FieldByName("items")
	var cached []byte
	for tag := byte('A'); tag <= 'D'; tag++ {
		id := string([]byte{0, 0, 0, 0, 0, 0, 0, tag})
		if cache.MapIndex(reflect.ValueOf(id)).IsValid() {
			cached = append(cached, tag)
		}
	}
	drops := bytes.Count(warnings.Bytes(), []byte("Message channel full, discarding msg..."))
	var rejected drainOverflow
	var loss drainPattern
	switch {
	case string(cached) == "ABC" && string(read) == "BC" && drops == 1:
		loss = retryInner
		t.Log("BCD: client discarded D, drain accepted BC")
	case string(cached) == "ABCD" && string(read) == "BC" && drops == 1:
		loss = retryMulti
		t.Log("BCD: MultiClient discarded D, drain accepted BC")
	case string(cached) == "ABCD" && string(read) == "BCD" && drops == 0:
		loss = retryDrain
		rejected = drainOverflow{count: 1, bytes: len(data) + 1, lastID: [8]byte{7: 'D'}}
		t.Log("BCD: no SDK discard, drain accepted BC and rejected D")
	default:
		t.Fatalf("unaccounted burst: cached=%s drain intake=%s SDK discards=%d", cached, read, drops)
	}
	if pattern != burstBCD && loss != pattern {
		t.Fatal("D did not hit the requested loss boundary")
	}
	return rejected, retry
}
