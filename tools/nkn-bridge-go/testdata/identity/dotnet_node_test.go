package identity

import (
	"bufio"
	"encoding/json"
	"os"
	"testing"
	"time"

	"github.com/golang/protobuf/proto"
	"github.com/gorilla/websocket"
	"github.com/nknorg/nkn-sdk-go/payloads"
)

// The .NET test launches two production children. Forward only their
// encrypted SDK envelopes; the relay doesn't receive either seed.
func TestDotNetLocalNode(t *testing.T) {
	mode := os.Getenv("NLINK_TEST_LOCAL_NODE")
	if mode != "1" && mode != "node-go" && mode != "supervisor" {
		t.Skip("requires .NET framing test")
	}
	v := readIdentityVectors(t)
	node := newLocalNode(t, v.PublicKeyB)
	if err := json.NewEncoder(os.Stdout).Encode(map[string]string{"rpc": node.rpc, "a": v.PublicKey, "b": v.PublicKeyB}); err != nil {
		t.Fatal(err)
	}
	type host struct {
		addr  [3]string
		lanes [3][2]*websocket.Conn
	}
	join := func(id, key string) host {
		t.Helper()
		var peer host
		sockets := map[string]*websocket.Conn{}
		for range 6 {
			ws := node.accept(t)
			sockets[readRegistration(t, ws)] = ws
		}
		for i, suffix := range []string{"", "-media", "-bulk"} {
			addr := id + suffix + "." + key
			peer.addr[i] = addr
			original, numbered := sockets[addr], sockets["__0__."+addr]
			if original == nil || numbered == nil {
				t.Fatal("missing SDK registration")
			}
			peer.lanes[i] = [2]*websocket.Conn{original, numbered}
			// Only the original registers; the pending sibling must stay silent.
			if err := original.WriteJSON(map[string]any{"Action": "setClient", "Error": 0, "Result": struct{}{}}); err != nil {
				t.Fatal(err)
			}
		}
		return peer
	}
	in := bufio.NewScanner(os.Stdin)
	// Startup of the two framing children is not part of the SDK accept deadline.
	if mode != "supervisor" && (!in.Scan() || in.Text() != "connect") {
		t.Fatal("expected connect after child startup")
	}
	a := join("first", v.PublicKey)
	if mode == "supervisor" {
		if !in.Scan() || in.Text() != "drop-control" {
			t.Fatal("expected control disconnect request")
		}
		node.discoveryOff.Store(true)
		for _, ws := range a.lanes[0] {
			msg := websocket.FormatCloseMessage(websocket.CloseNormalClosure, "")
			if err := ws.WriteControl(websocket.CloseMessage, msg, time.Now().Add(time.Second)); err != nil {
				t.Fatal(err)
			}
		}
		if !in.Scan() || in.Text() != "reconnect" {
			t.Fatal("expected explicit reconnect")
		}
		node.discoveryOff.Store(false)
		assertRetired(t, a.lanes)
		a = join("first", v.PublicKey)
	}
	b := join("second", v.PublicKeyB)
	forward := func(from, to host, i int) {
		t.Helper()
		kind, raw, err := from.lanes[i][0].ReadMessage()
		if err != nil || kind != websocket.BinaryMessage {
			t.Fatal("missing SDK packet")
		}
		envelope := outboundEnvelope(t, raw, to.addr[i])
		var msg payloads.Message
		if proto.Unmarshal(envelope, &msg) != nil || !msg.Encrypted {
			t.Fatal("expected encrypted payload")
		}
		if err := to.lanes[i][0].WriteMessage(websocket.BinaryMessage, inboundPacket(t, from.addr[i], envelope)); err != nil {
			t.Fatal(err)
		}
	}
	for i := range 3 {
		forward(a, b, i)
		forward(b, a, i)
	}
	if mode == "node-go" {
		// The Node SDK calls ws.close() without a status code.
		assertClosedWith(t, a.lanes, websocket.CloseNoStatusReceived)
	} else {
		assertRetired(t, a.lanes)
	}
	assertRetired(t, b.lanes)
}
