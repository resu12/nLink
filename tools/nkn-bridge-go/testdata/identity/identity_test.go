package identity

import (
	"bytes"
	"crypto/sha1"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"os"
	"strconv"
	"strings"
	"testing"
	"testing/synctest"
	"time"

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

// Bind the actual connect seed once. The returned factory holds only a public key.
func identityLanes(seed []byte) (func(string) stdio.Lane, error) {
	account, err := nkn.NewAccount(seed)
	if err != nil {
		return nil, err
	}
	key := account.PubKey()
	return func(id string) stdio.Lane {
		return identityLane{nkn.NewClientAddr(address.MakeAddressString(key, id)).String()}
	}, nil
}

type vector struct {
	Input     string
	Lanes     []string
	publicKey string
}

type identityVectors struct {
	PublicKey  string
	PublicKeyB string
	Cases      []vector
	SeedErrors map[string]string
}

func readIdentityVectors(t *testing.T) identityVectors {
	t.Helper()
	data, err := os.ReadFile("vectors.json")
	if err != nil {
		t.Fatal(err)
	}
	var vectors identityVectors
	if err := json.Unmarshal(data, &vectors); err != nil {
		t.Fatal(err)
	}
	if len(vectors.Cases) == 0 {
		t.Fatal("no identity vectors")
	}
	if vectors.PublicKeyB == "" || vectors.PublicKeyB == vectors.PublicKey {
		t.Fatal("expected a distinct second public key")
	}
	for i := range vectors.Cases {
		vectors.Cases[i].publicKey = vectors.PublicKey
	}
	return vectors
}

func identitySeeds() ([]byte, []byte) {
	// Construct the same inputs as Node. Only the JSON command supplies seed bytes.
	seed := make([]byte, 32)
	seedB := make([]byte, 32)
	for i := range seed {
		seed[i] = byte(i)
		seedB[i] = byte(i + 32)
	}
	return seed, seedB
}

func TestSDKIdentity(t *testing.T) {
	vectors := readIdentityVectors(t)
	seed, seedB := identitySeeds()
	h, b := hex.EncodeToString(seed), base64.StdEncoding.EncodeToString(seed)
	hexB, base64B := hex.EncodeToString(seedB), base64.StdEncoding.EncodeToString(seedB)
	badHex, badBase64 := strings.Repeat("g", 64), strings.Repeat("!", 44)
	type request struct {
		test      vector
		fields    map[string]string
		rejection string
	}
	rpcs := []string{"https://rpc-a.test", "https://rpc-b.test"}
	rpcKeys := []string{"abaaf283", "6a213cc8"}
	first := vectors.Cases[0]
	second := first
	second.publicKey = vectors.PublicKeyB
	malformed := []request{
		{first, map[string]string{"seedHex": h, "seedBase64": b}, "conflict"},
		{first, map[string]string{"seedHex": badHex, "seedBase64": badBase64}, "conflict"},
		{first, map[string]string{"seedHex": h[1:]}, "invalidHex"},
		{first, map[string]string{"seedHex": badHex}, "invalidHex"},
		{first, map[string]string{"seedBase64": badBase64}, "invalidBase64"},
	}
	requests := []request{
		// Same identifier, A -> B -> rejected -> A. Only the seed changes identity.
		{first, map[string]string{"seedBase64": b}, ""},
		{second, map[string]string{"seedBase64": base64B}, ""},
		{first, map[string]string{"seedBase64": base64.StdEncoding.EncodeToString(append(seed, 32))}, "wrongSize"},
		{first, map[string]string{"seedBase64": b}, ""},
		// Each SDK rejection consumes RPC A; the next valid connect must select RPC B.
		{first, map[string]string{"seedHex": hex.EncodeToString(seed[:31])}, "wrongSize"},
		{first, map[string]string{"seedHex": " " + strings.ToUpper(h) + " ", "seedBase64": ""}, ""},
		{first, map[string]string{"seedBase64": "!" + strings.TrimSuffix(b, "="), "seedHex": ""}, ""},
	}
	// Follow every early rejection with a valid connect so two skipped turns can't cancel out.
	if len(vectors.Cases) < len(malformed) {
		t.Fatal("need a valid connect after each early rejection")
	}
	for i, v := range vectors.Cases {
		if i < len(malformed) {
			requests = append(requests, malformed[i])
		}
		requests = append(requests, request{v, map[string]string{"seedBase64": b}, ""})
	}
	for _, v := range vectors.Cases {
		requests = append(requests, request{v, map[string]string{"seedHex": h}, ""})
	}

	var out bytes.Buffer
	var diag diagnostics
	secrets := []string{strings.ToUpper(h), strings.TrimSuffix(b, "="), hexB, strings.ToUpper(hexB), strings.TrimSuffix(base64B, "=")}
	t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", "1")
	synctest.Test(t, func(t *testing.T) {
		reader, input := io.Pipe()
		done := make(chan error, 1)
		go func() { done <- stdio.RunIdentityFixture(reader, &out, &diag, identityLanes) }()
		defer func() {
			input.Close()
			if err := <-done; err != nil {
				t.Error("identity fixture failed")
			}
		}()
		enc := json.NewEncoder(input)
		for i, req := range requests {
			id := strconv.Itoa(i)
			cmd := map[string]any{"cmd": "connect", "id": "request-" + id, "connectId": id, "identifier": req.test.Input,
				"seedRpc": strings.Join(rpcs, ";"), "preflightRpcEnabled": true}
			for field, value := range req.fields {
				cmd[field] = value
				if value != "" {
					secrets = append(secrets, value)
				}
			}
			if err := enc.Encode(cmd); err != nil {
				t.Fatal("connect encoding failed")
			}
			if req.rejection != "" {
				// Let the error and then one health tick publish before sending the valid connect.
				synctest.Wait()
				time.Sleep(2 * time.Second)
				synctest.Wait()
			}
		}
	})
	for _, secret := range secrets {
		if bytes.Contains(out.Bytes(), []byte(secret)) || bytes.Contains(diag.Bytes(), []byte(secret)) {
			t.Fatal("seed echoed in protocol or diagnostics")
		}
	}

	// In one stream, rejections must not ACK or become ready, and the next
	// valid connect must still bind its own identity.
	dec := json.NewDecoder(&out)
	next := func() map[string]any {
		t.Helper()
		for {
			var r map[string]any
			if err := dec.Decode(&r); err == io.EOF {
				return nil
			} else if err != nil {
				t.Fatal("invalid fixture output")
			}
			switch r["event"] {
			case "rpc_preflight", "rpc_selected", "rpc_fallback_attempt", "ok", "ready", "error", "bridge_transport_health_summary":
				return r
			}
		}
	}
	rejected, selections := 0, 0
	for i, req := range requests {
		id := strconv.Itoa(i)
		if req.rejection == "" || req.rejection == "wrongSize" {
			preflight, selected := next(), next()
			if preflight["event"] != "rpc_preflight" || preflight["connectId"] != id ||
				selected["event"] != "rpc_selected" || selected["connectId"] != id ||
				selected["rpc"] != rpcs[selections%2] || selected["stage"] != "initial" || selected["tls"] != 0.0 {
				t.Fatalf("unexpected RPC progress or rotation for request %d", i)
			}
			selections++
		}
		r := next()
		if r["cmd"] != "connect" || r["id"] != "request-"+id {
			t.Fatalf("unexpected response for request %d", i)
		}
		if req.rejection != "" {
			if r["event"] != "error" || r["reason"] != vectors.SeedErrors[req.rejection] {
				t.Fatalf("expected %s rejection for request %d", req.rejection, i)
			}
			health := next()
			key := sha1.Sum([]byte(id))
			last := (selections - 1) % len(rpcs)
			if health["event"] != "bridge_transport_health_summary" || health["connect_id"] != id ||
				health["connect_key"] != hex.EncodeToString(key[:4]) || health["selected_rpc"] != rpcs[last] ||
				health["selected_rpc_key"] != rpcKeys[last] || health["selected_rpc_stage"] != "initial" {
				t.Fatalf("unexpected rejected-attempt health for request %d", i)
			}
			if health["ready_emitted"] != 0.0 || health["client_ready_age_ms"] != -1.0 ||
				health["control_ready"] != 0.0 || health["media_ready"] != 0.0 || health["bulk_ready"] != 0.0 {
				t.Fatalf("stale readiness after rejected request %d", i)
			}
			rejected++
			continue
		}
		if r["event"] != "ok" {
			t.Fatalf("valid request %d rejected", i)
		}
		ready := next()
		if ready["event"] != "ready" || ready["connectId"] != id || len(req.test.Lanes) != 3 || ready["address"] != ready["controlAddress"] {
			t.Fatalf("unexpected ready for request %d", i)
		}
		for j, field := range []string{"controlAddress", "mediaAddress", "bulkAddress"} {
			want := req.test.publicKey
			if req.test.Lanes[j] != "" {
				want = req.test.Lanes[j] + "." + want
			}
			if ready[field] != want {
				t.Errorf("request %d: %s mismatch", i, field)
			}
		}
	}
	if next() != nil {
		t.Fatal("extra connect response")
	}
	t.Logf("A -> B -> rejected -> A: 3 ACKs, 3 ready, 9 lane addresses; %d addresses per encoding, %d rejection summaries, 2 normalization cases; no seed echoes", 3*len(vectors.Cases), rejected)
}

type heldBulk struct {
	identityLane
	ready  func(string) error
	closed bool
}

func (l *heldBulk) Start(ready func(string) error, _ stdio.MessageCallback, _ func(bool) error) error {
	l.ready = ready
	return nil
}

func (l *heldBulk) Close() { l.closed = true }

func TestSDKIdentityStaleBulk(t *testing.T) {
	v := readIdentityVectors(t)
	a, b := identitySeeds()
	t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", "1")
	synctest.Test(t, func(t *testing.T) {
		var bulk []*heldBulk
		bind := func(seed []byte) (func(string) stdio.Lane, error) {
			lanes, err := identityLanes(seed)
			if err != nil {
				return nil, err
			}
			return func(id string) stdio.Lane {
				lane := lanes(id)
				if id != "peer-bulk" {
					return lane
				}
				held := &heldBulk{identityLane: lane.(identityLane)}
				bulk = append(bulk, held)
				return held
			}, nil
		}
		reader, input := io.Pipe()
		var out bytes.Buffer
		var diag diagnostics
		done := make(chan error, 1)
		go func() { done <- stdio.RunIdentityFixture(reader, &out, &diag, bind) }()
		defer func() {
			input.Close()
			if err := <-done; err != nil {
				t.Error("identity fixture failed")
			}
			for _, seed := range [][]byte{a, b} {
				h := hex.EncodeToString(seed)
				for _, secret := range []string{h, strings.ToUpper(h), base64.RawStdEncoding.EncodeToString(seed)} {
					if bytes.Contains(out.Bytes(), []byte(secret)) || bytes.Contains(diag.Bytes(), []byte(secret)) {
						t.Error("seed echoed in protocol or diagnostics")
					}
				}
			}
		}()
		enc := json.NewEncoder(input)
		for i, phase := range []string{"connect-A", "connect-B", "release-A", "release-B"} {
			start := out.Len()
			id := "B"
			if i == 0 {
				id = "A"
			}
			if i < 2 {
				seed := [][]byte{a, b}[i]
				if err := enc.Encode(map[string]string{"cmd": "connect", "id": id, "connectId": id,
					"identifier": "peer", "seedBase64": base64.StdEncoding.EncodeToString(seed)}); err != nil {
					t.Fatal("connect encoding failed")
				}
			} else {
				if len(bulk) != 2 || !bulk[0].closed || bulk[1].closed ||
					bulk[0].addr != "peer-bulk."+v.PublicKey || bulk[1].addr != "peer-bulk."+v.PublicKeyB {
					t.Fatal("expected retired A and current B bulk lanes")
				}
				lane := bulk[i-2]
				if lane.ready == nil || lane.ready(lane.addr) != nil {
					t.Fatalf("%s: bulk callback failed", phase)
				}
			}
			synctest.Wait()
			time.Sleep(2 * time.Second)
			synctest.Wait()
			dec := json.NewDecoder(bytes.NewReader(out.Bytes()[start:]))
			acks, ready, ticks := 0, 0, 0
			for {
				var r map[string]any
				if err := dec.Decode(&r); err == io.EOF {
					break
				} else if err != nil {
					t.Fatal("invalid fixture output")
				}
				switch r["event"] {
				case "error", "disconnected":
					t.Fatalf("%s: unexpected rejection or loss", phase)
				case "ok":
					acks++
					if r["cmd"] != "connect" || r["id"] != id {
						t.Fatalf("%s: wrong ACK", phase)
					}
				case "ready":
					ready++
					if r["connectId"] != "B" || r["address"] != r["controlAddress"] ||
						r["controlAddress"] != "peer."+v.PublicKeyB || r["mediaAddress"] != "peer-media."+v.PublicKeyB ||
						r["bulkAddress"] != "peer-bulk."+v.PublicKeyB {
						t.Fatalf("%s: wrong ready identity", phase)
					}
				case "bridge_transport_health_summary":
					ticks++
					want := 0.0
					if phase == "release-B" {
						want = 1
					}
					if r["connect_id"] != id || r["control_ready"] != 1.0 || r["media_ready"] != 1.0 ||
						r["bulk_ready"] != want || r["ready_emitted"] != want {
						t.Fatalf("%s: unexpected lane readiness", phase)
					}
				}
			}
			if ticks != 1 || acks != []int{1, 1, 0, 0}[i] || ready != []int{0, 0, 0, 1}[i] {
				t.Fatalf("%s: %d health ticks, %d ACKs, %d ready events", phase, ticks, acks, ready)
			}
		}
		t.Log("bulk flags 0/0/0/1; one ready with B addresses only after release-B")
	})
}
