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
	stopped      chan struct{}
	holdMedia    chan chan struct{}
	releaseMedia <-chan chan struct{}
}

// connect constructs control, media, bulk in that order. Give each triplet
// its own gate: only its media send can wait and only its control can release.
func newFixtureLanes() func(string) stdio.Lane {
	next := 0
	var gate chan chan struct{}
	return func(id string) stdio.Lane {
		l := &fixtureLane{id: id, stopped: make(chan struct{})}
		switch next {
		case 0:
			gate = make(chan chan struct{}, 1)
			l.releaseMedia = gate
		case 1:
			l.holdMedia = gate
		}
		next = (next + 1) % 3
		return l
	}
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
	select {
	case <-l.stopped:
		return errors.New("fixture lane closed")
	default:
	}
	switch destination {
	case "hold-media.fixture":
		release := make(chan struct{})
		select {
		case l.holdMedia <- release:
		default:
			return errors.New("media gate unavailable")
		}
		if err := l.receive("entered-media.fixture", "", data); err != nil {
			return err
		}
		select {
		case <-release:
			return l.receive(destination, "", data)
		case <-l.stopped:
			return errors.New("fixture lane closed")
		}
	case "release-media.fixture":
		select {
		case release := <-l.releaseMedia:
			close(release)
			return nil
		default:
			return errors.New("no held media send")
		}
	}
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
func (l *fixtureLane) Close() { close(l.stopped) }

func main() {
	if err := stdio.Run(os.Stdin, os.Stdout, os.Stderr, newFixtureLanes()); err != nil {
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
