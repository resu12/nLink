package identity

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"slices"
	"testing"

	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn/v2/util/address"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

type subscriptionLane struct {
	identityLane
	id    string
	probe *subscriptionProbe
}

func (l subscriptionLane) Subscribe(topic string) error {
	_, err := nkn.Subscribe(l.probe, l.id, topic, 1440, "", &nkn.TransactionConfig{Nonce: 17, FixNonce: true})
	return err
}

func (l subscriptionLane) Unsubscribe(topic, identifier string) error {
	if identifier != l.id {
		return fmt.Errorf("wrong control identifier")
	}
	_, err := nkn.Unsubscribe(l.probe, identifier, topic, &nkn.TransactionConfig{Nonce: 17, FixNonce: true})
	return err
}

func TestSDKSubscriptionCommands(t *testing.T) {
	v := readIdentityVectors(t)
	key, err := hex.DecodeString(v.PublicKey)
	if err != nil {
		t.Fatal(err)
	}
	probe := &subscriptionProbe{key: key}
	factory := func(id string) stdio.Lane {
		return subscriptionLane{identityLane{address.MakeAddressString(key, id)}, id, probe}
	}
	var commands, output bytes.Buffer
	enc := json.NewEncoder(&commands)
	type reply struct{ Event, Cmd, ID, ConnectID, Reason string }
	var want []reply
	for i, c := range v.Cases {
		id := fmt.Sprint(i)
		if err := enc.Encode(map[string]string{"cmd": "connect", "id": id, "connectId": id, "identifier": c.Input}); err != nil {
			t.Fatal(err)
		}
		want = append(want, reply{Event: "ok", Cmd: "connect", ID: id}, reply{Event: "ready", ConnectID: id})
		want = append(want, reply{Event: "screen_share_queue_state"})
		for _, cmd := range []string{"subscribe", "unsubscribe"} {
			if err := enc.Encode(map[string]string{"cmd": cmd, "id": cmd + id, "topic": " offline.subscribe "}); err != nil {
				t.Fatal(err)
			}
			want = append(want, reply{Event: "error", Cmd: cmd, ID: cmd + id, Reason: cmd + " failed."})
		}
	}
	want = append(want, reply{Event: "disconnected", Reason: "shutdown"})
	var diag diagnostics
	if err := stdio.Run(io.NopCloser(&commands), &output, &diag, factory); err != nil || diag.Len() != 0 {
		t.Fatal("bridge failed or emitted diagnostics")
	}
	var got []reply
	for _, line := range bytes.Split(bytes.TrimSpace(output.Bytes()), []byte{'\n'}) {
		var r reply
		if json.Unmarshal(line, &r) != nil || bytes.Contains(line, []byte(errUnsigned.Error())) {
			t.Fatal("invalid reply or unredacted SDK error")
		}
		got = append(got, r)
	}
	if !slices.Equal(got, want) || len(probe.txs) != 16 {
		t.Fatalf("unexpected subscription transcript: %d replies, %d payloads", len(got), len(probe.txs))
	}
	checkSubscriptionDigest(t, probe.txs)
}
