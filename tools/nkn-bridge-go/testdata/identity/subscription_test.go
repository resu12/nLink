package identity

import (
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
	"strings"
	"testing"

	"github.com/golang/protobuf/proto"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn/v2/pb"
	"github.com/nknorg/nkn/v2/transaction"
)

// No wallet or connected client. Capture the SDK payload at its signing
// boundary and refuse to sign; submission must never be reached.
type subscriptionProbe struct {
	*nkn.MultiClient
	key []byte
	txs []*pb.UnsignedTx
}

var errUnsigned = errors.New("stopped before signing")

func (p *subscriptionProbe) PubKey() []byte { return p.key }

func (p *subscriptionProbe) SignTransaction(tx *transaction.Transaction) error {
	p.txs = append(p.txs, tx.Transaction.UnsignedTx)
	return errUnsigned
}

func TestSDKSubscriptionPayloads(t *testing.T) {
	v := readIdentityVectors(t)
	key, err := hex.DecodeString(v.PublicKey)
	if err != nil || len(v.Cases) != 8 {
		t.Fatal("invalid subscription vectors")
	}
	const topic = "offline.subscribe"
	cfg := &nkn.TransactionConfig{Nonce: 17, FixNonce: true}
	p := &subscriptionProbe{key: key}
	for i, c := range v.Cases {
		id := c.Lanes[0]
		_, sub := nkn.Subscribe(p, id, topic, 1440, "", cfg)
		_, unsub := nkn.Unsubscribe(p, id, topic, cfg)
		if sub != errUnsigned || unsub != errUnsigned || len(p.txs) != 2*(i+1) {
			t.Fatalf("case %d: unexpected SDK outcome before signing", i)
		}
		for j, tx := range p.txs[2*i:] {
			var body proto.Message = &pb.Unsubscribe{}
			var expected proto.Message = &pb.Unsubscribe{Subscriber: key, Identifier: id, Topic: topic}
			kind := pb.PayloadType_UNSUBSCRIBE_TYPE
			if j == 0 {
				kind = pb.PayloadType_SUBSCRIBE_TYPE
				body = &pb.Subscribe{}
				expected = &pb.Subscribe{Subscriber: key, Identifier: id, Topic: topic, Duration: 1440}
			}
			if tx.Nonce != 17 || tx.Fee != 0 || tx.Payload.Type != kind ||
				proto.Unmarshal(tx.Payload.Data, body) != nil || !proto.Equal(body, expected) {
				t.Fatalf("case %d: unexpected %s fields", i, kind)
			}
		}
	}
	checkSubscriptionDigest(t, p.txs)
}

func checkSubscriptionDigest(t *testing.T, txs []*pb.UnsignedTx) {
	t.Helper()
	digest := sha256.New()
	for _, tx := range txs {
		raw, err := proto.Marshal(tx.Payload)
		if err != nil {
			t.Fatal(err)
		}
		fmt.Fprintf(digest, "%x\n", raw)
	}
	// Match subscription.cjs: lowercase payload hex plus LF in vector order.
	want, err := os.ReadFile("subscription.sha256")
	if err != nil || hex.EncodeToString(digest.Sum(nil)) != strings.TrimSpace(string(want)) {
		t.Fatal("unsigned subscription payloads differ from the shared digest")
	}
}
