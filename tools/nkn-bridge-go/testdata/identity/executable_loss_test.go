package identity

import (
	"bufio"
	"bytes"
	"io"
	"net"
	"os"
	"syscall"
	"testing"
	"time"

	"github.com/gorilla/websocket"
	"github.com/nknorg/nkn-sdk-go/payloads"
)

// ready requires just one registration per lane. Confirm both siblings
// have read setClient before testing loss or tearing down the sockets.
func (p *bridgeChild) verifySockets(t *testing.T, lanes [3][2]*websocket.Conn, peer string, pub, priv *[32]byte) func(i, k int, id byte) {
	t.Helper()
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
	for i := range lanes {
		deliver(i, 0, 1)
		deliver(i, 1, 2)
	}
	return deliver
}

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
	deliver := p.verifySockets(t, lanes, "peer."+v.PublicKeyB, pub, priv)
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

func TestBridgeExecutableCallbackBrokenOutput(t *testing.T) {
	t.Run("socket-close-errors", checkCallbackSocketClosed)
	v, _, pub, priv := sdkSendKeys(t)
	a, _ := identitySeeds()
	node := newLocalNode(t, v.PublicKeyB)
	p := startBridge(t)
	lanes := node.connect(t, p, "callback", "owner", v.PublicKey, a)
	peer := "peer." + v.PublicKeyB
	p.verifySockets(t, lanes, peer, pub, priv)
	// Leave an unfinished input record on the inherited pipe. Only an
	// asynchronous writer can notice stdout loss; the parent doesn't send
	// another command or close stdin to rescue the process.
	p.write(t, []byte(`{"cmd":"pi`))
	msg := &payloads.Payload{MessageId: bytes.Repeat([]byte{9}, 8), Data: bytes.Repeat([]byte{7}, 64*1024), NoReply: true}
	if err := lanes[0][0].WriteMessage(websocket.BinaryMessage, encryptedInbound(t, peer, msg, pub, priv)); err != nil {
		t.Fatal(err)
	}
	// Observe the SDK callback's binary output before breaking the pipe.
	p.event(t, "binary")
	header := make([]byte, 16)
	if _, err := io.ReadFull(p.out, header); err != nil || !bytes.Equal(header, drainFrame(0, peer, msg.Data)[:16]) {
		t.Fatal("expected control payload header")
	}
	if err := p.stdout.Close(); err != nil {
		t.Fatal(err)
	}
	if err := p.cmd.Wait(); err == nil || p.cmd.ProcessState.ExitCode() != 1 || p.stderr.String() != "Bridge stream failed.\n" {
		t.Fatal("asynchronous stdout loss did not terminate with the fixed diagnostic")
	}
	assertRetired(t, lanes)
}

func checkCallbackSocketClosed(t *testing.T) {
	reset := os.NewSyscallError("wsarecv", syscall.Errno(10054))
	for _, err := range []error{
		nil, os.ErrDeadlineExceeded, &websocket.CloseError{Code: websocket.CloseProtocolError},
		&net.OpError{Op: "write", Net: "tcp", Err: reset},
		&net.OpError{Op: "read", Net: "udp", Err: reset},
		&net.OpError{Op: "read", Net: "tcp", Err: os.ErrDeadlineExceeded},
	} {
		if matchesSocketClose(err, websocket.CloseNormalClosure, websocket.CloseGoingAway, websocket.CloseAbnormalClosure) {
			t.Fatalf("accepted non-closure: %v", err)
		}
	}
}
