// Package sdk adapts regular NKN SDK clients to the bridge. It has no Tuna dependencies.
package sdk

import (
	"context"
	"errors"
	"maps"
	"runtime"
	"slices"

	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/nknorg/nkngomobile"
)

// Send uses the SDK's encrypted fanout and a fresh message ID. With NoReply
// the returned handle is not a receipt and must never be awaited.
func Send(client *nkn.MultiClient, destinations *nkngomobile.StringArray, data []byte) error {
	_, err := client.Send(destinations, data, &nkn.MessageConfig{NoReply: true})
	return err
}

// Publish pages explicitly: v1.4.8 Publish keeps testing the first page's
// length. Include pending subscribers once and do not send on partial lookup.
func Publish(ctx context.Context, client *nkn.MultiClient, topic string, data []byte, txPool bool) error {
	limit := int(nkn.GetDefaultMessageConfig().Limit)
	var confirmed, pending []string
	for offset := 0; ; offset += limit {
		includePending := txPool && offset == 0
		page, err := subscriberPage(ctx, client, topic, offset, limit, includePending)
		if err != nil {
			return err
		}
		if err := ctx.Err(); err != nil {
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
	return Send(client, nkn.NewStringArray(destinations...), data)
}

// v1.4.8 uses unchecked type assertions on the RPC's subscriber arrays.
// Reject a malformed response like any other failed page, without echoing it.
func subscriberPage(ctx context.Context, client *nkn.MultiClient, topic string, offset, limit int, txPool bool) (_ *nkn.Subscribers, err error) {
	defer func() {
		if p := recover(); p != nil {
			if _, ok := p.(*runtime.TypeAssertionError); !ok {
				panic(p)
			}
			err = errors.New("invalid subscriber response")
		}
	}()
	return client.GetSubscribersContext(ctx, topic, offset, limit, false, txPool, nil)
}
