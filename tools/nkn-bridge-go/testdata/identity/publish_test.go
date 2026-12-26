package identity

import (
	"encoding/hex"
	"encoding/json"
	"testing"
	"testing/synctest"

	"github.com/golang/protobuf/proto"
	"github.com/gorilla/websocket"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn/v2/pb"
)

func TestSDKPublish(t *testing.T) {
	testPublishDelivery(t, false)
}

func TestSDKPagedPublisherDelivery(t *testing.T) {
	testPublishDelivery(t, true)
}

func testPublishDelivery(t *testing.T, usePager bool) {
	t.Helper()
	v, sender, pub, priv := sdkSendKeys(t)
	_, b := identitySeeds()
	receiver, err := nkn.NewAccount(b)
	if err != nil {
		t.Fatal("invalid synthetic receiver")
	}
	control := readSendVectors(t)[0]
	data, err := hex.DecodeString(control.Hex)
	if err != nil {
		t.Fatal(err)
	}
	for _, source := range []string{"subscribers", "subscribersInTxPool", "empty"} {
		t.Run(source, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				cfg := nkn.GetDefaultClientConfig()
				cfg.MsgCacheCleanupInterval = -1
				rx, in := openSDKPipes(t, cfg, receiver, control.Recipient, v.PublicKey, 0)
				replies := captureSDKSendLane(rx, in[0])
				const topic = "offline.publish"
				queries := 0
				lookup := func(params json.RawMessage) any {
					queries++
					var q map[string]any
					if json.Unmarshal(params, &q) != nil || q["topic"] != topic || q["offset"] != 0.0 ||
						q["limit"] != 1000.0 || q["txPool"] != true || q["meta"] != false {
						t.Error("unexpected subscriber lookup")
					}
					page := map[string][]string{"subscribers": {}, "subscribersInTxPool": {}}
					if source != "empty" {
						page[source] = []string{rx.Address()}
					}
					return page
				}
				cfg = nkn.GetDefaultClientConfig()
				cfg.MsgCacheCleanupInterval = -1
				tx, out := openSDKPipesWithSubscribers(t, cfg, sender, control.Sender, v.PublicKeyB, 0, lookup)
				writes := captureSDKSendLane(tx, out[0])
				if tx.Address() != control.Sender+"."+v.PublicKey || rx.Address() != control.Recipient+"."+v.PublicKeyB {
					t.Fatal("unexpected SDK addresses")
				}
				var publishErr error
				if usePager {
					publishErr = (pagedPublisher{tx}).Publish(topic, data, true)
				} else {
					publishErr = tx.Publish(topic, data, &nkn.MessageConfig{TxPool: true})
				}
				synctest.Wait()
				if source == "empty" {
					// v1.4.8 returns nil. The Node-compatible pager must reject.
					var want error
					if usePager {
						want = nkn.ErrNoDestination
					}
					if publishErr != want || queries != 1 || len(writes.packet) != 0 {
						t.Fatalf("no subscribers: error=%v lookups=%d writes=%d", publishErr, queries, len(writes.packet))
					}
					return
				}
				if publishErr != nil {
					t.Fatal(publishErr)
				}
				if queries != 1 || len(writes.packet) != 1 {
					t.Fatalf("lookups=%d sends=%d", queries, len(writes.packet))
				}
				envelope := outboundEnvelope(t, <-writes.packet, rx.Address())
				sent := decryptEnvelope(t, envelope, pub, priv)
				if !sent.NoReply || len(sent.MessageId) != nkn.MessageIDSize || hex.EncodeToString(sent.Data) != control.Hex {
					t.Fatal("unexpected publish payload")
				}
				// Replace only the routing wrapper. The SDK Message has no topic field.
				body, err := proto.Marshal(&pb.InboundMessage{Src: tx.Address(), Payload: envelope})
				if err != nil {
					t.Fatal(err)
				}
				frame, err := proto.Marshal(&pb.ClientMessage{MessageType: pb.ClientMessageType_INBOUND_MESSAGE, Message: body})
				if err != nil || in[0].WriteMessage(websocket.BinaryMessage, frame) != nil {
					t.Fatal("offline publish delivery failed")
				}
				synctest.Wait()
				if len(rx.OnMessage.C) != 1 || len(replies.packet) != 0 {
					t.Fatalf("deliveries=%d replies=%d", len(rx.OnMessage.C), len(replies.packet))
				}
				checkMessage(t, <-rx.OnMessage.C, tx.Address(), sent)
			})
		})
	}
}
