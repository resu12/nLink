package identity

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"io"
	"sync"
	"testing"
	"testing/synctest"

	"github.com/golang/protobuf/proto"
	"github.com/gorilla/websocket"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn-sdk-go/payloads"
	"github.com/nknorg/nkn/v2/crypto/ed25519"
	"github.com/nknorg/nkn/v2/pb"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

func startControlPeer(t *testing.T, id, key string, lane stdio.Lane, out io.Writer) *io.PipeWriter {
	t.Helper()
	reader, input := io.Pipe()
	var diag diagnostics
	done := make(chan error, 1)
	go func() {
		done <- stdio.Run(reader, out, &diag, func(name string) stdio.Lane {
			if name == id {
				return lane
			}
			return identityLane{name + "." + key}
		})
	}()
	t.Cleanup(func() {
		input.Close()
		if err := <-done; err != nil || diag.Len() != 0 {
			t.Errorf("%s: bridge error or unexpected diagnostics", id)
		}
	})
	if err := json.NewEncoder(input).Encode(map[string]string{"cmd": "connect", "identifier": id}); err != nil {
		t.Fatal(err)
	}
	synctest.Wait()
	return input
}

func TestSDKControlRetryAfterSaturation(t *testing.T) {
	for _, tc := range []struct {
		name string
		loss drainPattern
	}{{"multiclient", retryMulti}, {"drain", retryDrain}} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) { checkControlRetry(t, tc.loss, false) })
		})
	}
}

func checkControlRetry(t *testing.T, loss drainPattern, dotnet bool) {
	v, sender, senderPub, receiverPriv := sdkSendKeys(t)
	_, seed := identitySeeds()
	receiver, err := nkn.NewAccount(seed)
	if err != nil {
		t.Fatal(err)
	}
	pub, ok := ed25519.PublicKeyToCurve25519PublicKey((*[32]byte)(receiver.PubKey()))
	if !ok {
		t.Fatal("invalid receiver public key")
	}
	priv := ed25519.PrivateKeyToCurve25519PrivateKey((*[64]byte)(sender.PrivKey()))
	control := readSendVectors(t)[0]
	data, err := hex.DecodeString(control.Hex)
	if err != nil {
		t.Fatal(err)
	}
	src, dst := control.Sender+"."+v.PublicKey, control.Recipient+"."+v.PublicKeyB
	tx := newSendLane(t, sender, control.Sender, v.PublicKeyB)
	cfg := nkn.GetDefaultClientConfig()
	cfg.MsgChanLen, cfg.MsgCacheCleanupInterval = 1, -1
	mc, pipes := openSDKPipes(t, cfg, receiver, control.Recipient, v.PublicKey, 0)
	rx := &drainLane{identityLane: identityLane{mc.Address()}, t: t, mc: mc, ws: pipes[0], queue: make(chan *nkn.Message, 2)}
	if tx.client.Address() != src || mc.Address() != dst || cap(mc.OnMessage.C) != 1 {
		t.Fatal("unexpected SDK peers or receive capacity")
	}
	input := startControlPeer(t, control.Sender, v.PublicKey, tx, io.Discard)
	release := make(chan struct{})
	resume := sync.OnceFunc(func() { close(release) })
	defer resume()
	out := &heldStdout{release: release}
	startControlPeer(t, control.Recipient, v.PublicKeyB, rx, out)
	out.Reset() // Discard connect events only.
	if dotnet {
		writeChatResult(t, map[string]string{"Source": src, "Destination": dst})
	}

	// Replace only the node routing wrapper. Forward the SDK's encrypted
	// payload verbatim, including its independently generated message ID.
	send := func(body []byte) ([]byte, *payloads.Payload) {
		t.Helper()
		wire := controlSendFrame(dst, body)
		if dotnet {
			// Block for the actual transport write, including the ACK-timeout retry.
			wire = readChatSend(t, dst)
			body = wire[16+len(dst):]
		}
		if _, err := input.Write(wire); err != nil {
			t.Fatal(err)
		}
		synctest.Wait()
		if len(tx.packet) != 1 {
			t.Fatalf("expected one SDK send, got %d", len(tx.packet))
		}
		envelope := outboundEnvelope(t, <-tx.packet, dst)
		sent := decryptEnvelope(t, envelope, senderPub, receiverPriv)
		if len(sent.MessageId) != nkn.MessageIDSize || sent.Type != payloads.PayloadType_BINARY ||
			!sent.NoReply || !bytes.Equal(sent.Data, body) {
			t.Fatal("invalid control send")
		}
		in, err := proto.Marshal(&pb.InboundMessage{Src: tx.client.Address(), Payload: envelope})
		if err != nil {
			t.Fatal(err)
		}
		frame, err := proto.Marshal(&pb.ClientMessage{MessageType: pb.ClientMessageType_INBOUND_MESSAGE, Message: in})
		if err != nil {
			t.Fatal(err)
		}
		return frame, sent
	}
	var first *payloads.Payload
	// Only the background pressure (A/B/C) uses synthetic SDK IDs.
	packet := func(tag byte) []byte {
		if tag == 'D' {
			frame, sent := send(data)
			first = sent
			return frame
		}
		return encryptedInbound(t, src, &payloads.Payload{
			Type: payloads.PayloadType_BINARY, MessageId: []byte{0, 0, 0, 0, 0, 0, 0, tag},
			NoReply: true, Data: []byte{tag},
		}, pub, priv)
	}
	if err := rx.ws.WriteMessage(websocket.BinaryMessage, packet('A')); err != nil {
		t.Fatal(err)
	}
	synctest.Wait()
	if !bytes.Equal(out.Bytes(), drainFrame(0, src, []byte{'A'})[:7]) {
		t.Fatal("stdout did not block on A")
	}
	inner := mc.GetDefaultClient().OnMessage
	var decrypted, drained []*nkn.Message
	inner.Callback = receiveGate(func(msg *nkn.Message) {
		decrypted = append(decrypted, msg)
		inner.C <- msg
	})
	rx.observe = func(msg *nkn.Message) { drained = append(drained, msg) }
	forceDrop(t, rx, packet, loss)
	inner.Callback, rx.observe = nil, nil
	if len(decrypted) != 3 || len(inner.C) != 0 || len(mc.OnMessage.C) != 0 {
		t.Fatal("expected B, C and the original control payload at the inner client with no SDK backlog")
	}
	checkMessage(t, decrypted[2], src, first)
	var lost drainOverflow
	if loss == retryDrain {
		lost = drainOverflow{count: 1, bytes: len(first.Data), lastID: [nkn.MessageIDSize]byte(first.MessageId)}
	}
	if len(drained) != 2+lost.count || rx.overflow != lost || len(rx.queue) != 2 {
		t.Fatal("first control payload did not hit the selected saturated queue")
	}
	resume()
	synctest.Wait()
	var backlog []byte
	for _, tag := range []byte("ABC") {
		backlog = append(backlog, drainFrame(0, src, []byte{tag})...)
	}
	if !bytes.Equal(out.Bytes(), backlog) || len(rx.queue) != 0 {
		t.Fatal("expected only A/B/C after releasing stdout")
	}
	out.Reset()
	if dotnet {
		writeChatResult(t, chatResult{SDKID: first.MessageId})
	}

	// Only the standalone case simulates the resend. Both use SDK-generated IDs.
	retry, second := send(data)
	if !bytes.Equal(first.Data, second.Data) || bytes.Equal(first.MessageId, second.MessageId) {
		t.Fatal("expected identical resend bytes with a fresh SDK ID")
	}
	delivered := checkRetryDelivery(t, rx, retry, src, second, out, drainFrame(0, src, first.Data))
	if dotnet {
		writeChatResult(t, chatResult{SDKID: second.MessageId, Frame: delivered})
	} else {
		checkRetryDelivery(t, rx, retry, src, second, out, nil)
	}
	fresh := append(bytes.Clone(data), 'E')
	frame, third := send(fresh)
	if bytes.Equal(first.Data, third.Data) || bytes.Equal(third.MessageId, second.MessageId) || bytes.Equal(third.MessageId, first.MessageId) {
		t.Fatal("fresh message reused a previous ID or payload")
	}
	delivered = checkRetryDelivery(t, rx, frame, src, third, out, drainFrame(0, src, third.Data))
	if rx.overflow != lost || len(tx.packet) != 0 {
		t.Fatal("unexpected extra drop or send")
	}
	if dotnet {
		writeChatResult(t, chatResult{SDKID: third.MessageId, Frame: delivered})
	} else {
		t.Log("first lost, fresh-ID resend delivered once, duplicate suppressed, fresh payload delivered once")
	}
}
