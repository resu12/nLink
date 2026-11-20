// stdio-fixture is a test peer, not a deployable NKN bridge.
package main

import (
	"errors"
	"fmt"
	"os"

	"github.com/resu12/nlink/tools/nkn-bridge-go/internal/stdio"
)

type fixtureLane struct {
	id      string
	receive func(string, string, []byte) error
}

func (l *fixtureLane) Start(ready func(string) error, receive func(string, string, []byte) error) error {
	l.receive = receive
	return ready(l.id + ".fixture")
}

func (l *fixtureLane) Subscribe(topic string) error {
	// Same SDK stimulus as tests/nLink.SmokeTests.Core/Fixtures/bridge-receive-sdk.cjs.
	return l.receive("sender.fixture", topic, []byte{0, 10, 13, 128, 255})
}

func (l *fixtureLane) Send(destination string, data []byte) error {
	if destination != "loopback.fixture" {
		return errors.New("offline fixture has no outbound peer")
	}
	return l.receive(destination, "", data)
}
func (*fixtureLane) Close() {}

func main() {
	if err := stdio.Run(os.Stdin, os.Stdout, os.Stderr, func(id string) stdio.Lane { return &fixtureLane{id: id} }); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
