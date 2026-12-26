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

func startSDKPeer(t *testing.T, base, id, key string, lane stdio.Lane, out io.Writer) *io.PipeWriter {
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
	if err := json.NewEncoder(input).Encode(map[string]string{"cmd": "connect", "identifier": base}); err != nil {
		t.Fatal(err)
	}
	synctest.Wait()
	return input
}

// A peer sends and drains on the same MultiClient and WebSocket. The reverse
// leg is an application ACK, not an SDK reply or a second registration.
type sdkPeer struct {
	*drainLane
	channel   int
	control   string
	sends     *sdkSendLane
	input     *io.PipeWriter
	out       heldStdout
	pub, priv *[32]byte
	round     byte
}

func (p *sdkPeer) BeginSend(dst string, data []byte) (func() error, error) {
	return p.sends.BeginSend(dst, data)
}

func sdkPair(t *testing.T, channel int) (*sdkPeer, *sdkPeer) {
	t.Helper()
	return openSDKPair(t, channel, true)
}

func openSDKPair(t *testing.T, channel int, standalone bool) (*sdkPeer, *sdkPeer) {
	t.Helper()
	v := readIdentityVectors(t)
	a, b := identitySeeds()
	vectors := readSendVectors(t)
	base, lane := vectors[0], vectors[channel]
	open := func(seed []byte, base, id, key, nodeKey string) *sdkPeer {
		t.Helper()
		account, err := nkn.NewAccount(seed)
		if err != nil || hex.EncodeToString(account.PubKey()) != key {
			t.Fatal("invalid synthetic SDK peer")
		}
		pub, ok := ed25519.PublicKeyToCurve25519PublicKey((*[32]byte)(account.PubKey()))
		if !ok {
			t.Fatal("invalid SDK public key")
		}
		cfg := nkn.GetDefaultClientConfig()
		cfg.MsgChanLen, cfg.MsgCacheCleanupInterval = 1, -1
		mc, pipes := openSDKPipes(t, cfg, account, id, nodeKey, 0)
		if mc.Address() != id+"."+key || cap(mc.OnMessage.C) != 1 {
			t.Fatal("unexpected SDK peer or receive capacity")
		}
		p := &sdkPeer{
			channel: channel, control: base + "." + key,
			drainLane: &drainLane{identityLane: identityLane{mc.Address()}, t: t, mc: mc, ws: pipes[0], queue: make(chan *nkn.Message, 2)},
			sends:     captureSDKSendLane(mc, pipes[0]),
			pub:       pub,
			priv:      ed25519.PrivateKeyToCurve25519PrivateKey((*[64]byte)(account.PrivKey())),
		}
		if standalone {
			p.input = startSDKPeer(t, base, id, key, p, &p.out)
			p.out.Reset() // Discard connect events only.
		}
		return p
	}
	return open(a, base.Sender, lane.Sender, v.PublicKey, v.PublicKeyB), open(b, base.Recipient, lane.Recipient, v.PublicKeyB, v.PublicKey)
}

// Replace only the node routing wrapper. Both SDKs see the same encrypted payload.
func (p *sdkPeer) sendTo(t *testing.T, dst *sdkPeer, wire []byte) ([]byte, *payloads.Payload) {
	t.Helper()
	if _, err := p.input.Write(wire); err != nil {
		t.Fatal(err)
	}
	synctest.Wait()
	return p.routedPacket(t, dst, wire)
}

func (p *sdkPeer) routedPacket(t *testing.T, dst *sdkPeer, wire []byte) ([]byte, *payloads.Payload) {
	t.Helper()
	if len(p.sends.packet) != 1 {
		t.Fatalf("expected one SDK send, got %d", len(p.sends.packet))
	}
	envelope := outboundEnvelope(t, <-p.sends.packet, dst.addr)
	sent := decryptEnvelope(t, envelope, p.pub, dst.priv)
	if len(sent.MessageId) != nkn.MessageIDSize || sent.Type != payloads.PayloadType_BINARY ||
		!sent.NoReply || !bytes.Equal(wire, sdkSendFrame(p.channel, dst.addr, sent.Data)) {
		t.Fatal("invalid SDK send")
	}
	return inboundPacket(t, p.addr, envelope), sent
}

func inboundPacket(t *testing.T, src string, envelope []byte) []byte {
	t.Helper()
	in, err := proto.Marshal(&pb.InboundMessage{Src: src, Payload: envelope})
	if err != nil {
		t.Fatal(err)
	}
	frame, err := proto.Marshal(&pb.ClientMessage{MessageType: pb.ClientMessageType_INBOUND_MESSAGE, Message: in})
	if err != nil {
		t.Fatal(err)
	}
	return frame
}

func (p *sdkPeer) loseToSaturation(t *testing.T, from *sdkPeer, frame []byte, first *payloads.Payload, loss drainPattern) {
	t.Helper()
	rx, out, mc, src := p.drainLane, &p.out, p.mc, from.addr
	release := make(chan struct{})
	resume := sync.OnceFunc(func() { close(release) })
	defer resume()
	out.release = release
	// Give A/B/C fresh IDs each round so MultiClient cannot deduplicate
	// the pressure. D always retains the actual sender's SDK ID.
	p.round++
	packet := func(tag byte) []byte {
		if tag == 'D' {
			return frame
		}
		return encryptedInbound(t, src, &payloads.Payload{
			Type: payloads.PayloadType_BINARY, MessageId: []byte{0, 0, 0, 0, 0, 0, p.round, tag},
			NoReply: true, Data: []byte{tag},
		}, p.pub, from.priv)
	}
	if err := rx.ws.WriteMessage(websocket.BinaryMessage, packet('A')); err != nil {
		t.Fatal(err)
	}
	synctest.Wait()
	if !bytes.Equal(out.Bytes(), drainFrame(p.channel, src, []byte{'A'})[:7]) {
		t.Fatal("stdout did not block on A")
	}
	inner := mc.GetDefaultClient().OnMessage
	var decrypted, drained []*nkn.Message
	inner.Callback = receiveGate(func(msg *nkn.Message) {
		decrypted = append(decrypted, msg)
		inner.C <- msg
	})
	rx.observe = func(msg *nkn.Message) { drained = append(drained, msg) }
	before := rx.overflow
	forceDrop(t, rx, packet, loss)
	inner.Callback, rx.observe = nil, nil
	if len(decrypted) != 3 || len(inner.C) != 0 || len(mc.OnMessage.C) != 0 {
		t.Fatal("expected B, C and the original payload at the inner client with no SDK backlog")
	}
	checkMessage(t, decrypted[2], src, first)
	want := before
	if loss == retryDrain {
		want.count++
		want.bytes += len(first.Data)
		want.lastID = [nkn.MessageIDSize]byte(first.MessageId)
	}
	if len(drained) != 2+(want.count-before.count) || rx.overflow != want || len(rx.queue) != 2 {
		t.Fatalf("round %d: payload did not hit the selected saturated queue", p.round)
	}
	resume()
	synctest.Wait()
	var backlog []byte
	for _, tag := range []byte("ABC") {
		backlog = append(backlog, drainFrame(p.channel, src, []byte{tag})...)
	}
	if !bytes.Equal(out.Bytes(), backlog) || len(rx.queue) != 0 {
		t.Fatal("expected only A/B/C after releasing stdout")
	}
	out.Reset()
}

func TestSDKControlRetryAfterSaturation(t *testing.T) {
	for _, tc := range []struct {
		name string
		loss drainPattern
	}{{"multiclient", retryMulti}, {"drain", retryDrain}} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) { checkControlRetry(t, tc.loss) })
		})
	}
}

func checkControlRetry(t *testing.T, loss drainPattern) {
	tx, rx := sdkPair(t, 0)
	data, err := hex.DecodeString(readSendVectors(t)[0].Hex)
	if err != nil {
		t.Fatal(err)
	}
	wire := sdkSendFrame(0, rx.addr, data)
	initial, first := tx.sendTo(t, rx, wire)
	rx.loseToSaturation(t, tx, initial, first, loss)
	lost := rx.overflow
	retry, second := tx.sendTo(t, rx, wire)
	if !bytes.Equal(first.Data, second.Data) || bytes.Equal(first.MessageId, second.MessageId) {
		t.Fatal("expected identical resend bytes with a fresh SDK ID")
	}
	checkRetryDelivery(t, rx.drainLane, retry, tx.addr, second, &rx.out, drainFrame(0, tx.addr, data))
	checkRetryDelivery(t, rx.drainLane, retry, tx.addr, second, &rx.out, nil)
	fresh := append(bytes.Clone(data), 'E')
	frame, third := tx.sendTo(t, rx, sdkSendFrame(0, rx.addr, fresh))
	if bytes.Equal(first.Data, third.Data) || bytes.Equal(third.MessageId, second.MessageId) || bytes.Equal(third.MessageId, first.MessageId) {
		t.Fatal("fresh message reused a previous ID or payload")
	}
	checkRetryDelivery(t, rx.drainLane, frame, tx.addr, third, &rx.out, drainFrame(0, tx.addr, fresh))
	if rx.overflow != lost || len(tx.sends.packet) != 0 || len(rx.sends.packet) != 0 {
		t.Fatal("unexpected extra drop or send")
	}
	t.Log("first lost, fresh-ID resend delivered once, duplicate suppressed, fresh payload delivered once")
}
