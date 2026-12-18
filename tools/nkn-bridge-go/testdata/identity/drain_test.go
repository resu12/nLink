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

// Two fixed workers: the SDK reader never waits for a stdout write. Overflow
// fails this bounded experiment; it is not a production drop policy.
type drainLane struct {
	identityLane
	t       *testing.T
	mc      *nkn.MultiClient
	ws      *websocket.Conn
	queue   chan *nkn.Message
	workers sync.WaitGroup
}

func (l *drainLane) Start(ready func(string) error, publish stdio.MessageCallback, _ func(bool) error) error {
	l.workers.Go(func() {
		defer close(l.queue)
		for msg := range l.mc.OnMessage.C {
			select {
			case l.queue <- msg:
			default:
				l.t.Error("receive fixture exceeded two waiting messages")
				return
			}
		}
	})
	l.workers.Go(func() {
		for msg := range l.queue {
			// The bridge callback, not the connect ID, owns session admission.
			ok, err := publish(msg.Src, "", msg.Data)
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

func TestSDKReceiveDrain(t *testing.T) {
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
		for _, action := range []string{"drain", "reconnect", "shutdown"} {
			t.Run(lane.Channel+"/"+action, func(t *testing.T) {
				synctest.Test(t, func(t *testing.T) {
					checkDrain(t, i, lane, action, v, receiver, pub, priv)
				})
			})
		}
	}
}

func checkDrain(t *testing.T, index int, lane sendVector, action string, v identityVectors, receiver *nkn.Account, pub, priv *[32]byte) {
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
	go func() {
		done <- stdio.Run(reader, out, &diag, func(id string) stdio.Lane {
			if id == lane.Recipient {
				return current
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

	// Return the exact expected stdout record, including lane and media metadata.
	inject := func(tag byte) []byte {
		t.Helper()
		payload := append(bytes.Clone(data), tag)
		frame := encryptedInbound(t, src, &payloads.Payload{
			Type: payloads.PayloadType_BINARY, MessageId: []byte{0, 0, 0, 0, 0, 0, 0, tag},
			NoReply: true, Data: payload,
		}, pub, priv)
		if err := current.ws.WriteMessage(websocket.BinaryMessage, frame); err != nil {
			t.Fatal(err)
		}
		synctest.Wait()
		if len(current.mc.GetDefaultClient().OnMessage.C) != 0 || len(current.mc.OnMessage.C) != 0 {
			t.Fatal("message left in SDK instead of draining")
		}
		secondary := ""
		if lane.Channel == "media" {
			secondary = fmt.Sprintf("ver=4;b=%d", time.Now().UnixMilli())
		}
		want := make([]byte, 16)
		want[1], want[2], want[3] = 2, 2, byte(index)
		binary.LittleEndian.PutUint16(want[6:], uint16(len(src)))
		binary.LittleEndian.PutUint16(want[8:], uint16(len(secondary)))
		binary.LittleEndian.PutUint32(want[10:], uint32(len(payload)))
		return append(append(want, src+secondary...), payload...)
	}
	a := inject('A')
	if !bytes.Equal(out.Bytes(), a[:7]) {
		t.Fatal("A did not block inside its header")
	}
	b := inject('B')
	c := inject('C')
	if cap(current.queue) != 2 || len(current.queue) != 2 || !bytes.Equal(out.Bytes(), a[:7]) {
		t.Fatal("expected B and C queued behind the blocked A")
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
	case "drain":
		if !bytes.Equal(out.Bytes(), append(b, c...)) || len(current.queue) != 0 {
			t.Fatal("expected exactly B then C after A")
		}
		out.Reset()
	case "reconnect":
		connected("replacement")
		if old.queue != nil || !old.mc.IsClosed() || !old.mc.GetDefaultClient().IsClosed() {
			t.Fatal("old SDK or drain still active")
		}
		d := inject('D')
		if !bytes.Equal(out.Bytes(), d) {
			t.Fatal("expected only the replacement's D")
		}
		out.Reset()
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
}
