package identity

import (
	"bufio"
	"bytes"
	"io"
	"os"
	"testing"
	"time"

	"github.com/gorilla/websocket"
	"github.com/nknorg/nkn-sdk-go/payloads"
)

func TestBridgeExecutableLaneLoss(t *testing.T) {
	v, _, pub, priv := sdkSendKeys(t)
	a, _ := identitySeeds()
	node := newLocalNode(t, v.PublicKeyB)
	r, w, err := os.Pipe()
	if err != nil {
		t.Fatal(err)
	}
	defer r.Close()
	defer w.Close()
	p := startBridgeWithStderr(t, w)
	w.Close() // Only the child owns the write end now.
	diag := bufio.NewReader(r)
	lanes := node.connect(t, p, "loss", "owner", v.PublicKey, a)
	peer := "peer." + v.PublicKeyB
	deliver := func(i, k int, id byte) {
		t.Helper()
		source := peer
		if k != 0 {
			source = "__0__." + peer
		}
		msg := &payloads.Payload{MessageId: bytes.Repeat([]byte{id}, 8), Data: []byte{0, id, 255}, NoReply: true}
		start := time.Now().UnixMilli()
		if err := lanes[i][k].WriteMessage(websocket.BinaryMessage, encryptedInbound(t, source, msg, pub, priv)); err != nil {
			t.Fatal(err)
		}
		p.receive(t, i, peer, msg.Data, start)
	}
	// Lane readiness only needs one registration. Put a read barrier behind
	// both registrations so a delayed sibling can't mask a real loss.
	for i := range lanes {
		deliver(i, 0, 1)
		deliver(i, 1, 2)
	}
	// Don't let automatic redial replace a lost socket between assertions.
	node.discoveryOff.Store(true)
	for i, name := range []string{"media", "bulk"} {
		for _, ws := range lanes[i+1] {
			ws.Close()
		}
		line, err := diag.ReadString('\n')
		if err != nil || line != "Ignoring "+name+" disconnect while control channel remains authoritative (Disconnected)\n" {
			t.Fatalf("missing or unexpected %s loss observation: %v", name, err)
		}
	}

	// Both optional losses have been observed. Control must still deliver.
	deliver(0, 0, 3)
	for _, ws := range lanes[0] {
		ws.Close()
	}
	if p.event(t, "disconnected")["reason"] != "Disconnected" {
		t.Fatal("expected control disconnect")
	}
	p.command(t, map[string]any{"cmd": "shutdown"})
	p.finish(t)
	if _, err := diag.ReadByte(); err != io.EOF {
		t.Fatal("unexpected further loss notice")
	}
}
