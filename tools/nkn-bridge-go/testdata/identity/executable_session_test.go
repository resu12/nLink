package identity

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"runtime"
	"slices"
	"sync"
	"sync/atomic"
	"syscall"
	"testing"
	"time"

	"github.com/gorilla/websocket"
	"github.com/nknorg/nkn-sdk-go/payloads"
)

type localNode struct {
	rpc          string
	connections  chan *websocket.Conn
	discoveryOff atomic.Bool
}

// Both discovery and the returned WebSocket are on this private loopback
// listener. Only synthetic identities are used; no NKN peer is contacted.
func newLocalNode(t *testing.T, key string) *localNode {
	t.Helper()
	node := &localNode{connections: make(chan *websocket.Conn, 6)}
	server := httptest.NewUnstartedServer(nil)
	listener := server.Listener.Addr().(*net.TCPAddr)
	if !listener.IP.IsLoopback() {
		server.Close()
		t.Fatal("expected a loopback-only listener")
	}
	var upgrading sync.WaitGroup
	server.Config.Handler = http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if websocket.IsWebSocketUpgrade(r) {
			// Server.Close doesn't join a handler once the connection is hijacked.
			upgrading.Add(1)
			defer upgrading.Done()
			ws, err := (&websocket.Upgrader{}).Upgrade(w, r, nil)
			if err != nil {
				t.Error("could not accept local SDK WebSocket")
				return
			}
			select {
			case node.connections <- ws:
			default:
				ws.Close()
				t.Error("unexpected extra SDK socket")
			}
			return
		}
		var req struct{ Method string }
		if r.Method != "POST" || json.NewDecoder(r.Body).Decode(&req) != nil || req.Method != "getwsaddr" {
			t.Error("unexpected request to local discovery service")
			w.WriteHeader(400)
			return
		}
		if node.discoveryOff.Load() {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		json.NewEncoder(w).Encode(map[string]any{"result": map[string]string{"addr": listener.String(), "pubkey": key}})
	})
	server.Start()
	node.rpc = server.URL
	t.Cleanup(func() {
		server.Close()
		upgrading.Wait()
		close(node.connections)
		for ws := range node.connections {
			ws.Close()
			t.Error("unclaimed SDK socket")
		}
	})
	return node
}

func (n *localNode) accept(t *testing.T) *websocket.Conn {
	t.Helper()
	select {
	case ws := <-n.connections:
		t.Cleanup(func() { ws.Close() })
		deadline := time.Now().Add(8 * time.Second)
		ws.SetReadDeadline(deadline)
		ws.SetWriteDeadline(deadline)
		return ws
	case <-time.After(5 * time.Second):
		t.Fatal("SDK didn't open the expected local socket")
		return nil
	}
}

// Require the ACK before registering any socket, and a pong with bulk
// withheld. An extra/early ready is an unexpected protocol event.
func (n *localNode) connect(t *testing.T, p *bridgeChild, id, base, key string, seed []byte) [3][2]*websocket.Conn {
	t.Helper()
	p.command(t, map[string]any{"cmd": "connect", "id": id, "connectId": id, "identifier": base, "seedBase64": seed, "seedRpc": n.rpc, "numSubClients": 1})
	if r := p.event(t, "ok"); r["cmd"] != "connect" || r["id"] != id {
		t.Fatal("missing connect ACK")
	}
	return n.register(t, p, id, base, key)
}

func (n *localNode) register(t *testing.T, p *bridgeChild, id, base, key string) [3][2]*websocket.Conn {
	t.Helper()
	peers := make(map[string]*websocket.Conn)
	for range 6 {
		ws := n.accept(t)
		peers[readRegistration(t, ws)] = ws
	}
	var lanes [3][2]*websocket.Conn
	addresses := []string{base + "." + key, base + "-media." + key, base + "-bulk." + key}
	for i, addr := range addresses {
		if i == 2 {
			p.command(t, map[string]any{"cmd": "ping", "id": "pending"})
			if p.event(t, "pong")["id"] != "pending" {
				t.Fatal("pending registration blocked ping")
			}
		}
		for k, prefix := range []string{"", "__0__."} {
			ws := peers[prefix+addr]
			if ws == nil || ws.WriteJSON(map[string]any{"Action": "setClient", "Error": 0, "Result": struct{}{}}) != nil {
				t.Fatal("wrong registration or socket lost")
			}
			lanes[i][k] = ws
		}
	}
	r := p.event(t, "ready")
	if r["connectId"] != id || r["protocol"] != 2.0 || fmt.Sprint(r["channels"]) != "[control media bulk]" || r["address"] != addresses[0] || r["controlAddress"] != addresses[0] || r["mediaAddress"] != addresses[1] || r["bulkAddress"] != addresses[2] {
		t.Fatal("wrong readiness or lane identities")
	}
	p.event(t, "screen_share_queue_state")
	return lanes
}

func assertRetired(t *testing.T, lanes [3][2]*websocket.Conn) {
	t.Helper()
	assertClosedWith(t, lanes, websocket.CloseNormalClosure, websocket.CloseGoingAway, websocket.CloseAbnormalClosure)
}

func assertClosedWith(t *testing.T, lanes [3][2]*websocket.Conn, codes ...int) {
	t.Helper()
	for i, pair := range lanes {
		for k, ws := range pair {
			// Reject even a record that starts but is cut short by teardown.
			_, _, err := ws.NextReader()
			if !matchesSocketClose(err, codes...) {
				t.Fatalf("lane %d socket %d: expected close, not another record, timeout or protocol error: %v", i, k, err)
			}
		}
	}
}

func matchesSocketClose(err error, codes ...int) bool {
	if websocket.IsCloseError(err, codes...) {
		return true
	}
	// The Go SDK closes TCP directly. Winsock can report a reset instead
	// of the EOF that Gorilla maps to CloseAbnormalClosure. Never accept
	// that as the Node SDK's statusless WebSocket close.
	const wsaConnReset = syscall.Errno(10054)
	op, ok := err.(*net.OpError)
	return runtime.GOOS == "windows" && ok && op.Op == "read" && op.Net == "tcp" &&
		errors.Is(op.Err, wsaConnReset) && slices.Contains(codes, websocket.CloseAbnormalClosure)
}

func TestBridgeExecutableReconnect(t *testing.T) {
	t.Run("retirement-policy", func(t *testing.T) {
		reset := &net.OpError{Op: "read", Net: "tcp", Err: os.NewSyscallError("wsarecv", syscall.Errno(10054))}
		if matchesSocketClose(reset, websocket.CloseAbnormalClosure) != (runtime.GOOS == "windows") {
			t.Fatal("wrong classification of a Windows TCP read reset")
		}
		if matchesSocketClose(reset, websocket.CloseNoStatusReceived) || matchesSocketClose(reset, websocket.CloseNormalClosure) {
			t.Fatal("a TCP reset is not a statusless or normal WebSocket close")
		}
		if !matchesSocketClose(&websocket.CloseError{Code: websocket.CloseNoStatusReceived}, websocket.CloseNoStatusReceived) {
			t.Fatal("expected a statusless WebSocket close from Node")
		}
	})
	v := readIdentityVectors(t)
	a, b := identitySeeds()
	node := newLocalNode(t, v.PublicKeyB)
	p := startBridge(t)
	p.command(t, map[string]any{"cmd": "hello", "id": "hello", "protocol": 2})
	p.event(t, "hello_ok")
	old := node.connect(t, p, "A", "owner", v.PublicKey, a)
	current := node.connect(t, p, "B", "owner", v.PublicKeyB, b)
	assertRetired(t, old)
	p.command(t, map[string]any{"cmd": "shutdown"})
	p.finish(t)
	assertRetired(t, current)
}

func (p *bridgeChild) receive(t *testing.T, index int, source string, data []byte, earliest int64) {
	t.Helper()
	p.event(t, "binary")
	want := drainFrame(index, source, data)
	frame := make([]byte, len(want))
	if _, err := io.ReadFull(p.out, frame); err != nil {
		t.Fatal(err)
	}
	if index == 1 {
		var observed int64
		if _, err := fmt.Sscanf(string(frame[16+len(source):len(frame)-len(data)]), "ver=4;b=%d", &observed); err != nil || observed < earliest || observed > time.Now().UnixMilli() {
			t.Fatal("invalid media observation")
		}
		want = drainFrameAt(index, source, data, observed)
	}
	if !bytes.Equal(frame, want) {
		t.Fatalf("incorrect lane %d header, source, timestamp or data", index)
	}
}

func TestBridgeExecutableEncryptedTraffic(t *testing.T) {
	v, _, pub, priv := sdkSendKeys(t)
	a, _ := identitySeeds()
	node := newLocalNode(t, v.PublicKeyB)
	p := startBridge(t)
	lanes := node.connect(t, p, "traffic", "owner", v.PublicKey, a)
	p.command(t, map[string]any{"cmd": "setBulkSendPolicy", "id": "policy", "mode": "redundant2", "concurrency": 1})
	if r := p.event(t, "ok"); r["cmd"] != "setBulkSendPolicy" || r["id"] != "policy" {
		t.Fatal("missing policy ACK")
	}
	for i, vector := range readSendVectors(t) {
		data, err := hex.DecodeString(vector.Hex)
		if err != nil {
			t.Fatal(err)
		}
		peer := vector.Sender + "." + v.PublicKeyB
		// Inbound traffic on each socket establishes a read barrier behind
		// its registration response. A repeated ID isn't a second delivery.
		inject := func(k int, body []byte, id byte) {
			t.Helper()
			src := peer
			if k == 1 {
				src = "__0__." + peer
			}
			msg := &payloads.Payload{MessageId: bytes.Repeat([]byte{id}, 8), Data: body, NoReply: true}
			if err := lanes[i][k].WriteMessage(websocket.BinaryMessage, encryptedInbound(t, src, msg, pub, priv)); err != nil {
				t.Fatal(err)
			}
		}
		start := time.Now().UnixMilli()
		inject(0, data, 1)
		p.receive(t, i, peer, data, start)
		inject(1, data, 1)
		fresh := append([]byte{7}, data...)
		start = time.Now().UnixMilli()
		inject(1, fresh, 2)
		p.receive(t, i, peer, fresh, start)
		p.write(t, sdkSendFrame(i, peer, data))
		var shared []byte
		for k, ws := range lanes[i] {
			dest := peer
			if k == 1 {
				dest = "__0__." + peer
			}
			kind, raw, err := ws.ReadMessage()
			if err != nil || kind != websocket.BinaryMessage {
				t.Fatalf("missing lane %d subclient %d send: %v", i, k, err)
			}
			msg := decryptOutbound(t, raw, dest, pub, priv)
			if !msg.NoReply || msg.Type != payloads.PayloadType_BINARY || !bytes.Equal(msg.Data, data) || len(msg.MessageId) == 0 || (i == 2 && len(msg.MessageId) != 16) || (k == 1 && !bytes.Equal(msg.MessageId, shared)) {
				t.Fatalf("incorrect lane %d SDK payload or message identity", i)
			}
			shared = msg.MessageId
		}
	}
	p.command(t, map[string]any{"cmd": "shutdown"})
	p.finish(t)
	assertRetired(t, lanes)
}
