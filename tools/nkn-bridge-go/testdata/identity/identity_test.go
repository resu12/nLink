package identity

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"os"
	"testing"

	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn/v2/util/address"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

// Use the address builder from nkn.NewMultiClient, never its network constructor.
type identityLane struct{ addr string }

func (l identityLane) Start(ready func(string) error, _ stdio.MessageCallback, _ func(bool) error) error {
	return ready(l.addr)
}
func (identityLane) Subscribe(string) error { return errors.New("offline") }
func (identityLane) BeginSend(string, []byte) (func() error, error) {
	return nil, errors.New("offline")
}
func (identityLane) Close() {}

type diagnostics struct{ bytes.Buffer }

func (*diagnostics) Close() error { return nil }

func TestSDKIdentity(t *testing.T) {
	data, err := os.ReadFile("vectors.json")
	if err != nil {
		t.Fatal(err)
	}
	var vectors struct {
		PublicKey string
		Cases     []struct {
			Input string
			Lanes []string
		}
	}
	if err := json.Unmarshal(data, &vectors); err != nil {
		t.Fatal(err)
	}
	if len(vectors.Cases) == 0 {
		t.Fatal("no identity vectors")
	}

	// Same public test seed as Node. The fixture injects the account, not a stored identity.
	seed := make([]byte, 32)
	for i := range seed {
		seed[i] = byte(i)
	}
	account, err := nkn.NewAccount(seed)
	if err != nil {
		t.Fatal(err)
	}
	if got := hex.EncodeToString(account.PubKey()); got != vectors.PublicKey {
		t.Fatalf("public key = %q, want %q", got, vectors.PublicKey)
	}
	for _, tc := range vectors.Cases {
		t.Run(tc.Input, func(t *testing.T) {
			var in, out bytes.Buffer
			if err := json.NewEncoder(&in).Encode(map[string]string{"cmd": "connect", "identifier": tc.Input}); err != nil {
				t.Fatal(err)
			}
			err := stdio.Run(io.NopCloser(&in), &out, &diagnostics{}, func(id string) stdio.Lane {
				return identityLane{nkn.NewClientAddr(address.MakeAddressString(account.PubKey(), id)).String()}
			})
			if err != nil {
				t.Fatal(err)
			}
			ready := 0
			for dec := json.NewDecoder(&out); ; {
				var r map[string]any
				if err := dec.Decode(&r); err == io.EOF {
					break
				} else if err != nil {
					t.Fatal(err)
				}
				if r["event"] == "error" {
					t.Fatalf("bridge error: %v", r)
				}
				if r["event"] != "ready" {
					continue
				}
				ready++
				if len(tc.Lanes) != 3 || r["address"] != r["controlAddress"] {
					t.Fatal("invalid lane vector or control address alias")
				}
				for i, field := range []string{"controlAddress", "mediaAddress", "bulkAddress"} {
					want := vectors.PublicKey
					if tc.Lanes[i] != "" {
						want = tc.Lanes[i] + "." + want
					}
					if r[field] != want {
						t.Errorf("%s = %v, want %s", field, r[field], want)
					}
				}
			}
			if ready != 1 {
				t.Fatalf("got %d ready events, want 1", ready)
			}
		})
	}
}
