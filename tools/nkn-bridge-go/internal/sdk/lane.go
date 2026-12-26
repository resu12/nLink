package sdk

import (
	"context"
	"errors"
	"io"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	nkn "github.com/nknorg/nkn-sdk-go"
	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

// Bind consumes the seed before returning. A seedless connect gets one
// ephemeral identity, not a different key for every lane or RPC attempt.
func Bind(seed []byte) (stdio.LaneFactory, error) {
	account, err := nkn.NewAccount(seed)
	if err != nil {
		return nil, err
	}
	return func(c stdio.LaneConfig) stdio.Lane {
		return NewLane(account, c, nkn.GetDefaultClientConfig())
	}, nil
}

// NewLane takes ownership of a lane-specific SDK configuration. Dial hooks
// can be supplied by in-process callers, never by the wire protocol.
func NewLane(account *nkn.Account, c stdio.LaneConfig, cfg *nkn.ClientConfig) *Lane {
	cfg.SeedRPCServerAddr = nkn.NewStringArray(c.RPC)
	cfg.WSS = c.TLS
	cfg.ConnectRetries = -1 // The bridge owns RPC rotation and cancellation.
	cfg.MinReconnectInterval, cfg.MaxReconnectInterval = 1000, 16000
	cfg.AllowUnencrypted = false
	ctx, cancel := context.WithCancel(context.Background())
	return &Lane{account: account, config: c, opts: cfg, ctx: ctx, cancel: cancel}
}

type Lane struct {
	account *nkn.Account
	config  stdio.LaneConfig
	opts    *nkn.ClientConfig
	ctx     context.Context
	cancel  context.CancelFunc

	mu      sync.Mutex // Serializes admission with Close, never held over SDK I/O.
	client  *nkn.MultiClient
	workers sync.WaitGroup
	dropped atomic.Uint64
}

func (l *Lane) Start(ready func(string) error, publish stdio.MessageCallback, disconnected func(bool) error) error {
	// Start and Close belong to the command loop. Never block that loop on dial.
	l.workers.Go(func() {
		mc, err := nkn.NewMultiClientContext(l.ctx, l.account, l.config.Identifier, l.config.Subclients, true, l.opts)
		if err != nil {
			if l.ctx.Err() == nil {
				_ = disconnected(true)
			}
			return
		}
		defer func() {
			mc.Close()
			// Don't wait for the SDK's reliable-session linger timer.
			for _, c := range mc.GetClients() {
				c.Close()
			}
		}()
		l.mu.Lock()
		l.client = mc
		l.mu.Unlock()
		l.workers.Go(func() { l.watchReady(mc, ready, disconnected) })
		l.receive(mc, publish)
	})
	return nil
}

func (l *Lane) Close() {
	l.mu.Lock()
	l.cancel()
	l.mu.Unlock()
	l.workers.Wait()
}

func registered(mc *nkn.MultiClient) bool {
	for _, c := range mc.GetClients() {
		if c.IsReady() {
			return true
		}
	}
	return false
}

func (l *Lane) watchReady(mc *nkn.MultiClient, ready func(string) error, disconnected func(bool) error) {
	up := false
	for l.ctx.Err() == nil {
		if now := registered(mc); now != up {
			up = now
			if up {
				if ready(mc.Address()) != nil {
					return
				}
			} else if disconnected(false) != nil {
				return
			}
		}
		select {
		case <-l.ctx.Done():
			return
		case <-mc.ReadyChanged:
		}
	}
}

// Decouple SDK intake from the shared stdout writer with a bounded FIFO.
// Keep only protocol data, not the SDK reply closure or an unbounded backlog.
func (l *Lane) receive(mc *nkn.MultiClient, publish stdio.MessageCallback) {
	type incoming struct {
		source  string
		data    []byte
		arrived time.Time
	}
	queue := make(chan incoming, 64)
	defer close(queue)
	l.workers.Go(func() {
		for msg := range queue {
			if l.ctx.Err() != nil {
				return
			}
			if ok, err := publish(msg.source, "", msg.data, msg.arrived); err != nil || !ok {
				return
			}
		}
	})
	for {
		select {
		case <-l.ctx.Done():
			return
		case msg, ok := <-mc.OnMessage.C:
			if !ok {
				return
			}
			if !msg.Encrypted || (msg.Type != nkn.BinaryType && msg.Type != nkn.TextType) ||
				len(msg.Data) > 64*1024 || len(msg.Src) > 65535 {
				l.dropped.Add(1)
				continue
			}
			select {
			case queue <- incoming{msg.Src, msg.Data, time.Now()}:
			default:
				l.dropped.Add(1)
			}
		}
	}
}

// TakeReceiveDrops counts only messages rejected after SDK handoff.
func (l *Lane) TakeReceiveDrops() uint64 { return l.dropped.Swap(0) }

func (l *Lane) current() (*nkn.MultiClient, error) {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.ctx.Err() != nil {
		return nil, io.ErrClosedPipe
	}
	if l.client == nil || !registered(l.client) {
		return nil, stdio.ErrBulkNotReady
	}
	return l.client, nil
}

// Match the JavaScript SDK's sortable keys, including the original client.
func clientID(index int) string {
	if index == -1 {
		return ""
	}
	return "__" + strconv.Itoa(index) + "__"
}

func (l *Lane) ReadyClientIDs() []string {
	mc, err := l.current()
	if err != nil {
		return nil
	}
	var ids []string
	for i, c := range mc.GetClients() {
		if c.IsReady() {
			ids = append(ids, clientID(i))
		}
	}
	return ids
}

func (l *Lane) BeginSend(destination string, data []byte) (func() error, error) {
	return l.BeginDirectSend(destination, data, true)
}

func (l *Lane) BeginDirectSend(destination string, data []byte, noReply bool) (func() error, error) {
	return l.begin(noReply, func(mc *nkn.MultiClient) error {
		return Send(mc, nkn.NewStringArray(destination), data)
	})
}

func (l *Lane) BeginSendWithClient(id, destination string, data []byte, noReply bool, messageID []byte) (func() error, error) {
	return l.begin(noReply, func(mc *nkn.MultiClient) error {
		for i, c := range mc.GetClients() {
			if clientID(i) == id && c.IsReady() {
				_, err := mc.SendWithClient(i, nkn.NewStringArray(destination), data, &nkn.MessageConfig{NoReply: true, MessageID: messageID})
				return err
			}
		}
		return stdio.ErrBulkNotReady
	})
}

func (l *Lane) begin(noReply bool, send func(*nkn.MultiClient) error) (func() error, error) {
	if !noReply {
		return nil, errors.New("bridge sends require noReply")
	}
	mc, err := l.current()
	if err != nil {
		return nil, err
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.ctx.Err() != nil {
		return nil, io.ErrClosedPipe
	}
	done := make(chan error, 1)
	l.workers.Go(func() {
		err := send(mc)
		if errors.Is(err, nkn.ErrClientNotReady) {
			err = stdio.ErrBulkNotReady
		}
		done <- err
	})
	return func() error { return <-done }, nil
}

func (l *Lane) Publish(topic string, payload []byte, txPool bool) error {
	mc, err := l.current()
	if err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(l.ctx, 30*time.Second)
	defer cancel()
	return Publish(ctx, mc, topic, payload, txPool)
}

func (l *Lane) Subscribe(topic string) error {
	mc, err := l.current()
	if err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(l.ctx, 30*time.Second)
	defer cancel()
	_, err = mc.SubscribeContext(ctx, l.config.Identifier, topic, 1440, "", nil)
	if err != nil && strings.Contains(strings.ToLower(err.Error()), "duplicate subscription") {
		return nil
	}
	return err
}

func (l *Lane) Unsubscribe(topic, identifier string) error {
	mc, err := l.current()
	if err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(l.ctx, 30*time.Second)
	defer cancel()
	_, err = mc.UnsubscribeContext(ctx, identifier, topic, nil)
	return err
}
