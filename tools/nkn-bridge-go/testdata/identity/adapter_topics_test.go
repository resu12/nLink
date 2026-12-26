package identity

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"slices"
	"testing"
	"testing/synctest"

	"github.com/golang/protobuf/proto"
	"github.com/gorilla/websocket"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn/v2/pb"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/sdk"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

func TestAdapterTopics(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		v, account, pub, priv := sdkSendKeys(t)
		cfg := nkn.GetDefaultClientConfig()
		cfg.MsgCacheCleanupInterval = -1
		const id, topic = "owner", "nlink.test"
		dest := "subscriber." + v.PublicKeyB
		var calls []string
		var txs []*pb.Transaction
		sockets := configureSDKPipes(t, cfg, v.PublicKeyB, 1, func(method string, params json.RawMessage) any {
			calls = append(calls, method)
			switch method {
			case "getnoncebyaddr":
				return map[string]int{"nonce": 4, "nonceInTxPool": 5}
			case "sendrawtransaction":
				var p struct{ Tx string }
				var tx pb.Transaction
				if json.Unmarshal(params, &p) != nil {
					return nil
				}
				raw, err := hex.DecodeString(p.Tx)
				if err != nil || proto.Unmarshal(raw, &tx) != nil {
					return nil
				}
				txs = append(txs, &tx)
				return "synthetic"
			case "getsubscribers":
				var p struct {
					Topic  string
					TxPool bool
				}
				if json.Unmarshal(params, &p) != nil || p.Topic != topic || !p.TxPool {
					return nil
				}
				return map[string][]string{"subscribers": {}, "subscribersInTxPool": {dest}}
			}
			return nil
		})
		lane := sdk.NewLane(account, stdio.LaneConfig{Channel: "control", Identifier: id, RPC: "http://127.0.0.1:1"}, cfg)
		if err := lane.Start(func(string) error { return nil }, nil, nil); err != nil {
			t.Fatal(err)
		}
		ws := <-sockets
		defer ws.Close()
		defer lane.Close()
		readRegistration(t, ws)
		registerSocket(t, ws)
		if err := lane.Subscribe(topic); err != nil {
			t.Fatal(err)
		}
		data := []byte{1, 2, 0, 255}
		done := make(chan error, 1)
		go func() { done <- lane.Publish(topic, data, true) }()
		kind, packet, err := ws.ReadMessage()
		if err != nil || kind != websocket.BinaryMessage || <-done != nil {
			t.Fatal("publish failed")
		}
		msg := decryptOutbound(t, packet, dest, pub, priv)
		if !msg.NoReply || !bytes.Equal(msg.Data, data) {
			t.Fatal("wrong published bytes or reply mode")
		}
		if err := lane.Unsubscribe(topic, id); err != nil {
			t.Fatal(err)
		}
		if !slices.Equal(calls, []string{"getnoncebyaddr", "sendrawtransaction", "getsubscribers", "getnoncebyaddr", "sendrawtransaction"}) || len(txs) != 2 {
			t.Fatalf("RPC sequence: %v", calls)
		}
		for _, tx := range txs {
			if tx.GetUnsignedTx().GetNonce() != 5 || len(tx.Programs) != 1 {
				t.Fatal("expected signed subscription with pending nonce")
			}
		}
		a, b := txs[0].GetUnsignedTx().GetPayload(), txs[1].GetUnsignedTx().GetPayload()
		var sub pb.Subscribe
		var unsub pb.Unsubscribe
		if a.GetType() != pb.PayloadType_SUBSCRIBE_TYPE || proto.Unmarshal(a.Data, &sub) != nil || sub.Identifier != id || sub.Topic != topic || sub.Duration != 1440 || !bytes.Equal(sub.Subscriber, account.PubKey()) {
			t.Fatal("incorrect subscription")
		}
		if b.GetType() != pb.PayloadType_UNSUBSCRIBE_TYPE || proto.Unmarshal(b.Data, &unsub) != nil || unsub.Identifier != id || unsub.Topic != topic || !bytes.Equal(unsub.Subscriber, account.PubKey()) {
			t.Fatal("incorrect unsubscribe")
		}
	})
}
