package identity

import (
	"bytes"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"sync"
	"testing"
	"testing/synctest"
	"time"

	"github.com/gorilla/websocket"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn-sdk-go/payloads"
	"github.com/nknorg/nkn/v2/crypto/ed25519"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

// Fixed-size fixture observation, read after synctest.Wait or worker join.
// Never retain a rejected payload or wait for stdout to report overflow.
type drainOverflow struct {
	count, bytes int
	lastID       [nkn.MessageIDSize]byte
}

// Two fixed workers: the SDK reader never waits for a stdout write.
type drainLane struct {
	identityLane
	t            *testing.T
	mc           *nkn.MultiClient
	ws           *websocket.Conn
	queue        chan *nkn.Message
	workers      sync.WaitGroup
	overflow     drainOverflow
	observe      func(*nkn.Message)
	disconnected func(bool) error
}

func (l *drainLane) Start(ready func(string) error, publish stdio.MessageCallback, disconnected func(bool) error) error {
	l.disconnected = disconnected
	l.workers.Go(func() {
		defer close(l.queue)
		for msg := range l.mc.OnMessage.C {
			if l.observe != nil {
				l.observe(msg)
			}
			select {
			case l.queue <- msg:
			default:
				// Reject only this arrival. Queue pressure is not an SDK loss callback.
				l.overflow.count++
				l.overflow.bytes += len(msg.Data)
				copy(l.overflow.lastID[:], msg.MessageID)
			}
		}
	})
	l.workers.Go(func() {
		for msg := range l.queue {
			// The bridge callback, not the connect ID, owns session admission.
			ok, err := publish.Publish(msg.Src, "", msg.Data)
			if err != nil {
				l.t.Error(err)
			}
			if !ok {
				return
			}
		}
	})
	return ready(l.addr)
}

func (l *drainLane) Close() {
	l.mc.Close()
	l.mc.GetDefaultClient().Close()
	l.workers.Wait()
	l.queue = nil // Release any retired backlog after both workers have exited.
}

// Stop inside the first actual protocol frame, with its header incomplete.
type heldStdout struct {
	bytes.Buffer
	release chan struct{}
}

func (out *heldStdout) Write(p []byte) (int, error) {
	if len(p) >= 16 && p[0] == 0 && out.release != nil {
		out.Buffer.Write(p[:7])
		<-out.release
		out.release = nil
		out.Buffer.Write(p[7:])
		return len(p), nil
	}
	return out.Buffer.Write(p)
}

// Exercise the actual control publication path after simulated optional-lane loss.
type controlProbe struct {
	identityLane
	publish stdio.MessageCallback
}

func (p *controlProbe) Start(ready func(string) error, publish stdio.MessageCallback, _ func(bool) error) error {
	p.publish = publish
	return ready(p.addr)
}

type drainPattern int

const (
	pacedBC drainPattern = iota
	pacedBCD
	burstBCD
	retryInner
	retryMulti
	retryDrain
)

func TestSDKReceiveDrain(t *testing.T) {
	testDrain(t, pacedBC, "drain", "reconnect", "shutdown")
}

func TestSDKReceiveOverflow(t *testing.T) {
	testDrain(t, pacedBCD, "drain", "reconnect", "shutdown", "disconnect", "close")
}

func TestSDKReceiveBurst(t *testing.T) {
	testDrain(t, burstBCD, "drain", "reconnect", "shutdown", "disconnect", "close")
}

func TestSDKReceiveRetry(t *testing.T) {
	t.Run("inner", func(t *testing.T) { testDrain(t, retryInner, "drain") })
	t.Run("multiclient", func(t *testing.T) { testDrain(t, retryMulti, "drain") })
	t.Run("drain", func(t *testing.T) { testDrain(t, retryDrain, "drain") })
}

func TestSDKReceiveFreshID(t *testing.T) {
	t.Run("multiclient", func(t *testing.T) { testDrain(t, retryMulti, "fresh-id") })
	t.Run("drain", func(t *testing.T) { testDrain(t, retryDrain, "fresh-id") })
	t.Run("delivered", func(t *testing.T) { testDrain(t, pacedBC, "fresh-id") })
}

func testDrain(t *testing.T, pattern drainPattern, actions ...string) {
	v := readIdentityVectors(t)
	a, b := identitySeeds()
	sender, err := nkn.NewAccount(a)
	if err != nil || hex.EncodeToString(sender.PubKey()) != v.PublicKey {
		t.Fatal("invalid synthetic sender")
	}
	receiver, err := nkn.NewAccount(b)
	if err != nil || hex.EncodeToString(receiver.PubKey()) != v.PublicKeyB {
		t.Fatal("invalid synthetic receiver")
	}
	pub, ok := ed25519.PublicKeyToCurve25519PublicKey((*[32]byte)(receiver.PubKey()))
	if !ok {
		t.Fatal("invalid receiver public key")
	}
	priv := ed25519.PrivateKeyToCurve25519PrivateKey((*[64]byte)(sender.PrivKey()))
	for i, lane := range readSendVectors(t) {
		for _, action := range actions {
			t.Run(lane.Channel+"/"+action, func(t *testing.T) {
				synctest.Test(t, func(t *testing.T) {
					checkDrain(t, i, lane, action, pattern, v, receiver, pub, priv)
				})
			})
		}
	}
}

func checkDrain(t *testing.T, index int, lane sendVector, action string, pattern drainPattern, v identityVectors, receiver *nkn.Account, pub, priv *[32]byte) {
	open := func() *drainLane {
		cfg := nkn.GetDefaultClientConfig()
		cfg.MsgChanLen, cfg.MsgCacheCleanupInterval = 1, -1
		mc, pipes := openSDKPipes(t, cfg, receiver, lane.Recipient, v.PublicKey, 0)
		if cap(mc.OnMessage.C) != 1 || cap(mc.GetDefaultClient().OnMessage.C) != 1 {
			t.Fatal("expected one SDK receive slot")
		}
		return &drainLane{identityLane: identityLane{mc.Address()}, t: t, mc: mc, ws: pipes[0], queue: make(chan *nkn.Message, 2)}
	}
	current := open()
	src := lane.Sender + "." + v.PublicKey
	data, err := hex.DecodeString(lane.Hex)
	if err != nil {
		t.Fatal(err)
	}
	reader, input := io.Pipe()
	defer input.Close()
	release := make(chan struct{})
	resume := sync.OnceFunc(func() { close(release) })
	defer resume()
	out := &heldStdout{release: release}
	var diag diagnostics
	done := make(chan error, 1)
	control := &controlProbe{identityLane: identityLane{"receiver." + v.PublicKeyB}}
	go func() {
		done <- stdio.Run(reader, out, &diag, func(id string) stdio.Lane {
			if id == lane.Recipient {
				return current
			}
			if id == "receiver" {
				return control
			}
			return identityLane{id + "." + v.PublicKeyB}
		})
	}()
	command := func(cmd, id string) {
		t.Helper()
		if err := json.NewEncoder(input).Encode(map[string]string{
			"cmd": cmd, "id": id, "connectId": "same", "identifier": "receiver",
		}); err != nil {
			t.Fatal(err)
		}
		synctest.Wait()
	}
	event := func(name string) map[string]any {
		t.Helper()
		line, err := out.ReadBytes('\n')
		var record map[string]any
		if err != nil || json.Unmarshal(line, &record) != nil || record["event"] != name {
			t.Fatalf("expected %s, got missing or unexpected output", name)
		}
		return record
	}
	connected := func(id string) {
		t.Helper()
		ack := event("ok")
		if ack["cmd"] != "connect" || ack["id"] != id || event("ready")["connectId"] != "same" {
			t.Fatal("wrong connect ACK or ready")
		}
		event("screen_share_queue_state")
		if out.Len() != 0 {
			t.Fatal("extra output on connect")
		}
	}
	command("connect", "first")
	connected("first")

	packetWithID := func(tag, id byte) []byte {
		return encryptedInbound(t, src, &payloads.Payload{
			Type: payloads.PayloadType_BINARY, MessageId: []byte{0, 0, 0, 0, 0, 0, 0, id},
			NoReply: true, Data: append(bytes.Clone(data), tag),
		}, pub, priv)
	}
	packet := func(tag byte) []byte { return packetWithID(tag, tag) }
	// Exact stdout record, including lane and media metadata.
	wantFrame := func(tag byte) []byte {
		return drainFrame(index, src, append(bytes.Clone(data), tag))
	}
	inject := func(tag byte) []byte {
		t.Helper()
		if err := current.ws.WriteMessage(websocket.BinaryMessage, packet(tag)); err != nil {
			t.Fatal(err)
		}
		synctest.Wait()
		if len(current.mc.GetDefaultClient().OnMessage.C) != 0 || len(current.mc.OnMessage.C) != 0 {
			t.Fatal("message left in SDK instead of draining")
		}
		return wantFrame(tag)
	}
	a := inject('A')
	if !bytes.Equal(out.Bytes(), a[:7]) {
		t.Fatal("A did not block inside its header")
	}
	var b, c, retry []byte
	var rejected drainOverflow
	switch pattern {
	case pacedBC, pacedBCD:
		b = inject('B')
		c = inject('C')
	default:
		b, c = wantFrame('B'), wantFrame('C')
		rejected, retry = checkBurst(t, current, src, data, packet, pattern)
	}
	if cap(current.queue) != 2 || len(current.queue) != 2 || !bytes.Equal(out.Bytes(), a[:7]) || current.overflow != rejected || diag.Len() != 0 {
		t.Fatal("expected B and C queued behind the blocked A")
	}
	if pattern == pacedBCD {
		inject('D')
		rejected = drainOverflow{count: 1, bytes: len(data) + 1, lastID: [8]byte{7: 'D'}}
		if current.overflow != rejected || cap(current.queue) != 2 || len(current.queue) != 2 ||
			!bytes.Equal(out.Bytes(), a[:7]) || diag.Len() != 0 {
			t.Fatal("expected exactly D rejected with both FIFO slots occupied and A still blocked")
		}
		t.Logf("%s receive overflow: rejected D once (%d bytes), FIFO 2/2", lane.Channel, rejected.bytes)
	}
	old := current
	switch action {
	case "reconnect":
		current = open()
		command("connect", "replacement")
	case "shutdown":
		command("shutdown", "end")
	}
	if old.mc.IsClosed() || !bytes.Equal(out.Bytes(), a[:7]) {
		t.Fatal("retirement interrupted the admitted record")
	}
	resume()
	synctest.Wait()
	if !bytes.Equal(out.Next(len(a)), a) {
		t.Fatal("incomplete or altered A")
	}
	switch action {
	case "drain", "disconnect", "close", "fresh-id":
		if !bytes.Equal(out.Bytes(), append(b, c...)) || len(current.queue) != 0 {
			t.Fatal("expected exactly B then C after A")
		}
		out.Reset()
		switch {
		case action == "fresh-id":
			if pattern == pacedBC {
				// No loss: prove the original D was delivered before changing its ID.
				checkD(t, current, packet('D'), 'D', src, data, out, wantFrame('D'))
			}
			// Same D bytes, new ID F. Rule out suppression by identical ciphertext.
			fresh, repeat := packetWithID('D', 'F'), packetWithID('D', 'F')
			if bytes.Equal(fresh, repeat) {
				t.Fatal("expected independently encrypted copies of D with ID F")
			}
			checkD(t, current, fresh, 'F', src, data, out, wantFrame('D'))
			checkD(t, current, repeat, 'F', src, data, out, nil)
		case pattern == retryInner:
			checkD(t, current, retry, 'D', src, data, out, wantFrame('D'))
		case pattern == retryMulti || pattern == retryDrain:
			checkD(t, current, retry, 'D', src, data, out, nil)
		}
	case "reconnect":
		connected("replacement")
		if old.queue != nil || !old.mc.IsClosed() || !old.mc.GetDefaultClient().IsClosed() {
			t.Fatal("old SDK or drain still active")
		}
		if pattern != pacedBC {
			if current.overflow != (drainOverflow{}) {
				t.Fatal("replacement inherited overflow")
			}
			if err := old.disconnected(true); err != nil {
				t.Fatal(err)
			}
		}
	}
	if action != "shutdown" && (pattern != pacedBC || action == "reconnect" || action == "fresh-id") {
		tag := byte('E')
		if pattern == pacedBC && action == "reconnect" {
			tag = 'D'
		}
		want := inject(tag)
		if !bytes.Equal(out.Bytes(), want) || len(current.queue) != 0 || diag.Len() != 0 {
			t.Fatalf("expected only fresh %c after release", tag)
		}
		out.Reset()
	}
	if action == "disconnect" || action == "close" {
		// Pressure alone was silent on the protocol. Now signal a separate lane loss.
		closed := action == "close"
		reason := "Disconnected"
		if closed {
			reason = "Closed"
		}
		if err := current.disconnected(closed); err != nil {
			t.Fatal(err)
		}
		synctest.Wait()
		if lane.Channel == "control" {
			if event("disconnected")["reason"] != reason || out.Len() != 0 || diag.Len() != 0 {
				t.Fatal("expected exactly one control disconnect with the SDK reason")
			}
		} else {
			want := fmt.Sprintf("Ignoring %s disconnect while control channel remains authoritative (%s)\n", lane.Channel, reason)
			if out.Len() != 0 || diag.String() != want {
				t.Fatal("optional lane loss must be diagnostic only")
			}
			diag.Reset()
			source := "peer." + v.PublicKey
			probe := []byte{0, '\n', 0xff}
			ok, err := control.publish.Publish(source, "", probe)
			if err != nil || !ok || !bytes.Equal(out.Bytes(), drainFrame(0, source, probe)) {
				t.Fatal("control publication failed after optional lane loss")
			}
			out.Reset()
		}
	}
	if action != "shutdown" {
		command("shutdown", "end")
	}
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	default:
		t.Fatal("bridge did not exit after stdout resumed")
	}
	if event("disconnected")["reason"] != "shutdown" || out.Len() != 0 || diag.Len() != 0 ||
		current.queue != nil || !current.mc.IsClosed() || !current.mc.GetDefaultClient().IsClosed() {
		t.Fatal("expected a clean shutdown with no extra output or surviving drain")
	}
	if old.overflow != rejected || (current != old && current.overflow != (drainOverflow{})) {
		t.Fatal("overflow count changed during recovery or retirement")
	}
}

func drainFrame(index int, src string, payload []byte) []byte {
	return drainFrameAt(index, src, payload, time.Now().UnixMilli())
}

func drainFrameAt(index int, src string, payload []byte, observed int64) []byte {
	secondary := ""
	if index == 1 {
		secondary = fmt.Sprintf("ver=4;b=%d", observed)
	}
	want := make([]byte, 16)
	want[1], want[2], want[3] = 2, 2, byte(index)
	binary.LittleEndian.PutUint16(want[6:], uint16(len(src)))
	binary.LittleEndian.PutUint16(want[8:], uint16(len(secondary)))
	binary.LittleEndian.PutUint32(want[10:], uint32(len(payload)))
	return append(append(want, src+secondary...), payload...)
}
