// stdio-fixture is a test peer, not a deployable NKN bridge.
package main

import (
	"errors"
	"fmt"
	"os"
	"time"

	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

type fixtureLane struct {
	id           string
	receive      func(string, string, []byte) error
	disconnected func(bool) error
}

func (l *fixtureLane) Start(ready func(string) error, receive func(string, string, []byte) error, disconnected func(bool) error) error {
	l.receive, l.disconnected = receive, disconnected
	return ready(l.id + ".fixture")
}

func (l *fixtureLane) Subscribe(topic string) error {
	// Same SDK stimulus as tests/nLink.SmokeTests.Core/Fixtures/bridge-receive-sdk.cjs.
	return l.receive("sender.fixture", topic, []byte{0, 10, 13, 128, 255})
}

func (l *fixtureLane) Send(destination string, data []byte) error {
	if destination == "disconnect.fixture" || destination == "close.fixture" {
		return l.disconnected(destination == "close.fixture")
	}
	if destination == "topic-loopback.fixture" {
		return l.receive(destination, "ver=4;b=123", data)
	}
	if destination != "loopback.fixture" {
		return errors.New("offline fixture has no outbound peer")
	}
	return l.receive(destination, "", data)
}
func (*fixtureLane) Close() {}

func main() {
	if err := stdio.Run(os.Stdin, os.Stdout, os.Stderr, func(id string) stdio.Lane { return &fixtureLane{id: id} }); err != nil {
		printed := make(chan struct{})
		go func() {
			fmt.Fprintln(os.Stderr, err)
			close(printed)
		}()
		select {
		case <-printed:
		case <-time.After(stdio.DiagnosticWriteTimeout):
			// stderr is best-effort; exit also retires the blocked writer.
		}
		os.Exit(1)
	}
}
