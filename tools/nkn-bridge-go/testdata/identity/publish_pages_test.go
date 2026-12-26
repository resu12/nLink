package identity

import (
	"bytes"
	"compress/zlib"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"maps"
	"slices"
	"strings"
	"testing"
	"testing/synctest"

	"github.com/golang/protobuf/proto"
	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkn/v2/pb"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

// Fixture-only alternative to v1.4.8 Publish: inspect each returned page,
// request pending subscriptions only once and send only after all lookups.
type pagedPublisher struct{ client *nkn.MultiClient }

var _ stdio.Publisher = pagedPublisher{}

func (p pagedPublisher) Publish(topic string, data []byte, txPool bool) error {
	limit := int(nkn.GetDefaultMessageConfig().Limit)
	var confirmed, pending []string
	for offset := 0; ; offset += limit {
		includePending := txPool && offset == 0
		page, err := p.client.GetSubscribers(topic, offset, limit, false, includePending, nil)
		if err != nil {
			return err
		}
		if includePending {
			pending = slices.Collect(maps.Keys(page.SubscribersInTxPool.Map()))
		}
		current := page.Subscribers.Map()
		confirmed = slices.AppendSeq(confirmed, maps.Keys(current))
		if len(current) < limit {
			break
		}
	}
	destinations := append(confirmed, pending...)
	if len(destinations) == 0 {
		return nkn.ErrNoDestination
	}
	_, err := p.client.Send(nkn.NewStringArray(destinations...), data, &nkn.MessageConfig{NoReply: true})
	return err
}

// Characterize the pinned SDK before using Publish in a bridge. With a full
// first page v1.4.8 tests its size again even after the second page ends.
func TestSDKPublishPageBoundary(t *testing.T) {
	testPublishPages(t, false)
}

func TestSDKPagedPublisher(t *testing.T) {
	testPublishPages(t, true)
}

func testPublishPages(t *testing.T, usePager bool) {
	t.Helper()
	v, sender, _, _ := sdkSendKeys(t)
	control := readSendVectors(t)[0]
	data, err := hex.DecodeString(control.Hex)
	if err != nil {
		t.Fatal(err)
	}
	for _, tc := range []struct {
		name string
		tail int
		fail bool
	}{{"tail0", 0, false}, {"tail1", 1, false}, {"failedPage", 0, true}} {
		t.Run(tc.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				const topic = "offline.publish"
				first := make([]string, 1000)
				for i := range first {
					first[i] = fmt.Sprintf("peer%d.%s", i, v.PublicKeyB)
				}
				pending := "pending." + v.PublicKeyB
				last := []string{"last." + v.PublicKeyB}
				var offsets []int
				lookup := func(params json.RawMessage) any {
					var q struct {
						Topic         string
						Offset, Limit int
						TxPool, Meta  bool
					}
					if json.Unmarshal(params, &q) != nil || q.Topic != topic || q.Limit != 1000 || q.Meta || q.TxPool != (len(offsets) == 0) {
						t.Error("unexpected subscriber lookup")
					}
					offsets = append(offsets, q.Offset)
					switch len(offsets) {
					case 1:
						return map[string][]string{"subscribers": first, "subscribersInTxPool": {pending}}
					case 2:
						if tc.fail {
							return nil
						}
						return map[string][]string{"subscribers": last[:tc.tail]}
					default:
						return nil // Reject the first unnecessary page; never feed an unbounded loop.
					}
				}
				cfg := nkn.GetDefaultClientConfig()
				cfg.MsgCacheCleanupInterval = -1
				tx, out := openSDKPipesWithSubscribers(t, cfg, sender, control.Sender, v.PublicKeyB, 0, lookup)
				writes := captureSDKSendLane(tx, out[0])
				var publishErr error
				if usePager {
					publishErr = (pagedPublisher{tx}).Publish(topic, data, true)
				} else {
					publishErr = tx.Publish(topic, data, &nkn.MessageConfig{TxPool: true})
				}
				synctest.Wait()
				if usePager && !tc.fail {
					if publishErr != nil {
						t.Fatal(publishErr)
					}
					if !slices.Equal(offsets, []int{0, 1000}) || len(writes.packet) != 1 {
						t.Fatalf("pager: offsets=%v writes=%d", offsets, len(writes.packet))
					}
					want := append(append(first, last[:tc.tail]...), pending)
					checkPublishDestinations(t, <-writes.packet, want)
					return
				}
				want := []int{0, 1000}
				if !tc.fail {
					want = append(want, 2000)
				}
				if !slices.Equal(offsets, want) || publishErr == nil || !strings.Contains(publishErr.Error(), "fixture page limit") || len(writes.packet) != 0 {
					t.Fatalf("offsets=%v error=%v writes=%d", offsets, publishErr, len(writes.packet))
				}
			})
		})
	}
}

func checkPublishDestinations(t *testing.T, packet []byte, want []string) {
	t.Helper()
	var frame pb.ClientMessage
	if proto.Unmarshal(packet, &frame) != nil || frame.MessageType != pb.ClientMessageType_OUTBOUND_MESSAGE ||
		frame.CompressionType != pb.CompressionType_COMPRESSION_ZLIB {
		t.Fatal("expected compressed multi-recipient publish")
	}
	r, err := zlib.NewReader(bytes.NewReader(frame.Message))
	if err != nil {
		t.Fatal(err)
	}
	defer r.Close()
	raw, err := io.ReadAll(r)
	var message pb.OutboundMessage
	if err != nil || proto.Unmarshal(raw, &message) != nil || len(message.Payloads) != len(want) {
		t.Fatal("invalid publish packet or payload count")
	}
	// The SDK exposes each page as a map. Compare membership and multiplicity.
	slices.Sort(message.Dests)
	slices.Sort(want)
	if !slices.Equal(message.Dests, want) {
		t.Fatal("wrong publish recipients")
	}
}
