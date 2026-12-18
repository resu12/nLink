package identity

import (
	"bytes"
	"crypto/rand"
	"encoding/hex"
	"testing"
	"testing/synctest"

	"github.com/golang/protobuf/proto"
	"github.com/gorilla/websocket"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn-sdk-go/payloads"
	"github.com/nknorg/nkn/v2/crypto/ed25519"
	"github.com/nknorg/nkn/v2/pb"
	"golang.org/x/crypto/nacl/box"
)

func encryptedInbound(t *testing.T, src string, payload *payloads.Payload, pub, priv *[32]byte) []byte {
	t.Helper()
	marshal := func(msg proto.Message) []byte {
		data, err := proto.Marshal(msg)
		if err != nil {
			t.Fatal(err)
		}
		return data
	}
	var nonce [24]byte
	rand.Read(nonce[:])
	envelope := &payloads.Message{
		Encrypted: true, Nonce: nonce[:],
		Payload: box.Seal(nil, marshal(payload), &nonce, pub, priv),
	}
	inbound := &pb.InboundMessage{Src: src, Payload: marshal(envelope)}
	return marshal(&pb.ClientMessage{MessageType: pb.ClientMessageType_INBOUND_MESSAGE, Message: marshal(inbound)})
}

func TestSDKReceiveACK(t *testing.T) {
	v := readIdentityVectors(t)
	a, b := identitySeeds()
	sender, err := nkn.NewAccount(a)
	if err != nil || hex.EncodeToString(sender.PubKey()) != v.PublicKey {
		t.Fatal("invalid synthetic sender")
	}
	receiver, err := nkn.NewAccount(b)
	if err != nil || hex.EncodeToString(receiver.PubKey()) != v.PublicKeyB {
		t.Fatal("invalid synthetic recipient")
	}
	pub, ok := ed25519.PublicKeyToCurve25519PublicKey((*[32]byte)(receiver.PubKey()))
	if !ok {
		t.Fatal("invalid recipient public key")
	}
	priv := ed25519.PrivateKeyToCurve25519PrivateKey((*[64]byte)(sender.PrivKey()))
	for index, lane := range readSendVectors(t) {
		t.Run(lane.Channel, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				cfg := nkn.GetDefaultClientConfig()
				// Keep the normal duplicate TTL, but no background cache janitor outliving this test.
				cfg.MsgCacheCleanupInterval = -1
				mc, ws := openSDKPipe(t, cfg, receiver, lane.Recipient, v.PublicKey)
				src := lane.Sender + "." + v.PublicKey
				data, err := hex.DecodeString(lane.Hex)
				if err != nil || mc.Address() != lane.Recipient+"."+v.PublicKeyB {
					t.Fatal("invalid lane or receive vector")
				}

				var writes [][]byte
				var readErr error
				go func() {
					for {
						kind, packet, err := ws.ReadMessage()
						if err != nil {
							readErr = err
							return
						}
						if kind != websocket.BinaryMessage {
							t.Error("unexpected non-binary SDK write")
						}
						writes = append(writes, packet)
					}
				}()

				for flag, noReply := range []bool{false, true} {
					id := []byte{0, 0, 0, 0, 0, 0, 0, byte(2*index + flag + 1)}
					frame := encryptedInbound(t, src, &payloads.Payload{
						Type: payloads.PayloadType_BINARY, MessageId: id, Data: data, NoReply: noReply,
					}, pub, priv)
					for copyIndex := range 2 {
						if err := ws.WriteMessage(websocket.BinaryMessage, frame); err != nil {
							t.Fatal(err)
						}
						// Drain SDK processing and the output reader before checking for silence.
						synctest.Wait()
						if readErr != nil {
							t.Fatal(readErr)
						}
						if copyIndex == 0 {
							msg := mc.OnMessage.MaybeNext()
							if msg == nil || !msg.Encrypted || msg.Type != nkn.BinaryType || msg.NoReply != noReply ||
								msg.Src != src || !bytes.Equal(msg.MessageID, id) || !bytes.Equal(msg.Data, data) {
								t.Fatalf("NoReply=%t: missing or incorrect delivery", noReply)
							}
						}
						if mc.OnMessage.MaybeNext() != nil {
							t.Fatalf("NoReply=%t: duplicate delivery", noReply)
						}
						acks := 0
						for _, packet := range writes {
							reply := decryptOutbound(t, packet, src, pub, priv)
							if reply.Type == payloads.PayloadType_ACK && bytes.Equal(reply.ReplyToId, id) && len(reply.Data) == 0 {
								acks++
							}
						}
						t.Logf("NoReply=%t copy=%d ACKs=%d unexpected=%d", noReply, copyIndex+1, acks, len(writes)-acks)
						if len(writes) != 0 {
							t.Fatal("Go must not emit a reply without an explicit Reply call")
						}
					}
				}
			})
		})
	}
}
