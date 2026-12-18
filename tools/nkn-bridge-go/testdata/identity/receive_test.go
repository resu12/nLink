package identity

import (
	"bytes"
	"crypto/rand"
	"encoding/hex"
	"fmt"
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

func checkMessage(t *testing.T, msg *nkn.Message, src string, want *payloads.Payload) {
	t.Helper()
	if msg == nil || !msg.Encrypted || msg.Type != nkn.BinaryType || msg.NoReply != want.NoReply ||
		msg.Src != src || !bytes.Equal(msg.MessageID, want.MessageId) || !bytes.Equal(msg.Data, want.Data) {
		t.Fatalf("NoReply=%t: missing or incorrect delivery from %s", want.NoReply, src)
	}
}

type receiveGate func(*nkn.Message)

func (g receiveGate) OnMessage(msg *nkn.Message) { g(msg) }

func overlapCopies(t *testing.T, mc *nkn.MultiClient, pipes []*websocket.Conn, sources []string, frames [][]byte, want *payloads.Payload) {
	t.Helper()
	// Hold both decrypted copies before forwarding to the SDK's own MultiClient readers.
	release := make(chan struct{})
	defer close(release)
	var arrivals [2]*nkn.Message
	for i, ws := range pipes {
		in := mc.GetClient(i).OnMessage
		in.Callback = receiveGate(func(msg *nkn.Message) {
			arrivals[i] = msg
			<-release
			in.C <- msg
		})
		if err := ws.WriteMessage(websocket.BinaryMessage, frames[i]); err != nil {
			t.Fatal(err)
		}
	}
	synctest.Wait()
	for i, msg := range arrivals {
		checkMessage(t, msg, sources[i], want)
	}
	if mc.OnMessage.MaybeNext() != nil {
		t.Fatal("delivery before releasing both subclients")
	}
}

func TestSDKReceiveACK(t *testing.T) { checkSDKReceive(t, 0) }

func TestSDKReceiveOverlap(t *testing.T) { checkSDKReceive(t, 2) }

func checkSDKReceive(t *testing.T, subClients int) {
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
				mc, pipes := openSDKPipes(t, cfg, receiver, lane.Recipient, v.PublicKey, subClients)
				src := lane.Sender + "." + v.PublicKey
				data, err := hex.DecodeString(lane.Hex)
				if err != nil || mc.Address() != lane.Recipient+"."+v.PublicKeyB {
					t.Fatal("invalid lane or receive vector")
				}

				sources := make([]string, len(pipes))
				batches := 2 // Two sequential copies on the original, or one overlapping pair.
				if subClients > 0 {
					batches = 1
				}
				writes := make([][][]byte, len(pipes))
				readErrs := make([]error, len(pipes))
				for i, ws := range pipes {
					sources[i] = src
					if subClients > 0 {
						sources[i] = fmt.Sprintf("__%d__.%s", i, src)
					}
					go func() {
						for {
							kind, packet, err := ws.ReadMessage()
							if err != nil {
								readErrs[i] = err
								return
							}
							if kind != websocket.BinaryMessage {
								t.Error("unexpected non-binary SDK write")
							}
							writes[i] = append(writes[i], packet)
						}
					}()
				}
				synctest.Wait()

				for flag, noReply := range []bool{false, true} {
					id := []byte{0, 0, 0, 0, 0, 0, 0, byte(2*index + flag + 1)}
					want := &payloads.Payload{
						Type: payloads.PayloadType_BINARY, MessageId: id, Data: data, NoReply: noReply,
					}
					frames := make([][]byte, len(pipes))
					for i, source := range sources {
						frames[i] = encryptedInbound(t, source, want, pub, priv)
					}
					for copyIndex := range batches {
						if subClients > 0 {
							overlapCopies(t, mc, pipes, sources, frames, want)
						} else if err := pipes[0].WriteMessage(websocket.BinaryMessage, frames[0]); err != nil {
							t.Fatal(err)
						}
						// Drain SDK processing and the output reader before checking for silence.
						synctest.Wait()
						if copyIndex == 0 {
							checkMessage(t, mc.OnMessage.MaybeNext(), src, want)
						}
						if mc.OnMessage.MaybeNext() != nil {
							t.Fatalf("NoReply=%t: duplicate delivery", noReply)
						}
						acks, unexpected := 0, 0
						for i, packets := range writes {
							if readErrs[i] != nil {
								t.Fatal(readErrs[i])
							}
							for _, packet := range packets {
								reply := decryptOutbound(t, packet, sources[i], pub, priv)
								if reply.Type == payloads.PayloadType_ACK && bytes.Equal(reply.ReplyToId, id) && len(reply.Data) == 0 {
									acks++
								} else {
									unexpected++
								}
							}
						}
						t.Logf("NoReply=%t clients=%d batch=%d ACKs=%d unexpected=%d", noReply, len(pipes), copyIndex+1, acks, unexpected)
						if acks+unexpected != 0 {
							t.Fatal("Go must not emit a reply without an explicit Reply call")
						}
					}
				}
			})
		})
	}
}
