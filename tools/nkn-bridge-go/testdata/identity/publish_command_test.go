package identity

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"slices"
	"testing"
	"testing/synctest"

	nkn "github.com/nknorg/nkn-sdk-go"
)

func TestSDKPublishCommand(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		v, sender, pub, priv := sdkSendKeys(t)
		control := readSendVectors(t)[0]
		data, err := hex.DecodeString(control.Hex)
		if err != nil {
			t.Fatal(err)
		}
		type query struct {
			Topic         string
			Offset, Limit int
			TxPool        bool
		}
		var lookups []query
		receiver := control.Recipient + "." + v.PublicKeyB
		release := make(chan struct{})
		lookup := func(params json.RawMessage) any {
			var q query
			if json.Unmarshal(params, &q) != nil {
				t.Error("invalid publish query")
				return nil
			}
			lookups = append(lookups, q)
			page := map[string][]string{"subscribers": {}, "subscribersInTxPool": {}}
			switch q.Topic {
			case "empty":
				return page
			case "malformed":
				return map[string]any{"subscribers": []int{1}}
			case "failed":
				if q.Offset != 0 {
					return nil
				}
				for i := range 1000 {
					page["subscribers"] = append(page["subscribers"], fmt.Sprintf("peer%d.%s", i, v.PublicKeyB))
				}
			case "pending":
				<-release
				page["subscribersInTxPool"] = []string{receiver}
			default:
				t.Error("unexpected topic")
				return nil
			}
			return page
		}
		cfg := nkn.GetDefaultClientConfig()
		cfg.MsgCacheCleanupInterval = -1
		tx, ws := openSDKPipesWithSubscribers(t, cfg, sender, control.Sender, v.PublicKeyB, 0, lookup)
		writes := captureSDKSendLane(tx, ws[0])
		lane := struct {
			identityLane
			pagedPublisher
		}{identityLane{tx.Address()}, pagedPublisher{tx}}
		var output bytes.Buffer
		input := startSDKPeer(t, control.Sender, control.Sender, v.PublicKey, lane, &output)
		if bytes.Count(output.Bytes(), []byte(`"event":"ready"`)) != 1 {
			t.Fatal("expected one ready event")
		}
		output.Reset()

		var commands bytes.Buffer
		enc := json.NewEncoder(&commands)
		for i, id := range []string{"empty", "malformed", "failed", "pending"} {
			payload := data
			if id != "pending" {
				payload = []byte{byte(i + 1)}
			}
			if err := enc.Encode(map[string]any{"cmd": "publish", "id": id, "topic": " " + id + " ", "payloadBase64": payload}); err != nil {
				t.Fatal(err)
			}
		}
		commands.WriteString("{\"cmd\":\"ping\",\"id\":\"after\"}\n")
		if _, err := input.Write(commands.Bytes()); err != nil {
			close(release)
			t.Fatal(err)
		}
		synctest.Wait()
		want := []query{{"empty", 0, 1000, true}, {"malformed", 0, 1000, true}, {"failed", 0, 1000, true}, {"failed", 1000, 1000, false}, {"pending", 0, 1000, true}}
		if !slices.Equal(lookups, want) || len(writes.packet) != 0 {
			t.Error("unexpected subscriber lookup or early packet")
		}
		type reply struct{ Event, Cmd, ID, Reason, Type string }
		read := func(want reply) {
			line, err := output.ReadBytes('\n')
			var got reply
			if err != nil || json.Unmarshal(line, &got) != nil || got != want || bytes.Contains(line, []byte("fixture page limit")) {
				t.Errorf("unexpected reply for %s", want.ID)
			}
		}
		for _, id := range []string{"empty", "malformed", "failed"} {
			read(reply{Event: "error", Cmd: "publish", ID: id, Reason: "publish failed."})
		}
		if output.Len() != 0 {
			t.Error("early reply while subscriber lookup blocked")
		}
		close(release)
		synctest.Wait()
		read(reply{Event: "ok", Cmd: "publish", ID: "pending"})
		read(reply{Type: "pong", ID: "after"})
		if output.Len() != 0 || !slices.Equal(lookups, want) || len(writes.packet) != 1 {
			t.Fatal("expected exactly one publish and no extra replies")
		}
		writes.checkSend(t, control, receiver, pub, priv)
	})
}
