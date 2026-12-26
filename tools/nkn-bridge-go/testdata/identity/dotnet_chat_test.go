package identity

import (
	"bytes"
	"encoding/binary"
	"encoding/json"
	"io"
	"os"
	"strings"
	"testing"
	"testing/synctest"
)

// Driven only by GoSdkChatRetryTests. One process and SDK pair per session.
func TestSDKDotNetChatRetry(t *testing.T) {
	boundary := os.Getenv("NLINK_FIXTURE_CHAT_LOSS")
	if boundary == "" {
		t.Skip("requires the .NET chat sender")
	}
	queue, loseACK := strings.CutPrefix(boundary, "ack-")
	var loseAllACKs bool
	if loseACK {
		queue, loseAllACKs = strings.CutPrefix(queue, "all-")
	}
	synctest.Test(t, func(t *testing.T) {
		helper, host := sdkPair(t, 0)
		relay := newDotNetRelay(t, os.Stdin, queue, helper, host)

		first := relay(helper, host, !loseACK)
		if loseACK {
			relay(host, helper, true)
		}
		retries := 1
		if loseAllACKs {
			retries = 3
		}
		for range retries {
			if !bytes.Equal(first, relay(helper, host, false)) {
				t.Fatal("chat retry changed the envelope")
			}
			relay(host, helper, loseAllACKs)
		}
		if bytes.Equal(first, relay(helper, host, false)) {
			t.Fatal("expected a fresh chat envelope")
		}
		relay(host, helper, false)
	})
}

// Use one media pair for the entire stream, including the recovery keyframe.
func TestSDKDotNetMediaRecovery(t *testing.T) {
	boundary := os.Getenv("NLINK_FIXTURE_MEDIA_LOSS")
	if boundary == "" {
		t.Skip("requires the .NET media sender")
	}
	queue, partial := strings.CutPrefix(boundary, "partial-")
	synctest.Test(t, func(t *testing.T) {
		tx, rx := sdkPair(t, 1)
		relay := newDotNetRelay(t, os.Stdin, queue, tx, rx)
		relay(tx, rx, false) // Initial keyframe.
		if partial {
			relay(tx, rx, false) // First fragment of frame 1.
		}
		relay(tx, rx, true)  // Last (or only) fragment of frame 1.
		relay(tx, rx, false) // Ordinary frame exposes the gap.
		relay(tx, rx, false) // Recovery keyframe.
		relay(tx, rx, false) // Fresh ordinary frame.
	})
}

func newDotNetRelay(t *testing.T, input io.Reader, queue string, sender, receiver *sdkPeer) func(*sdkPeer, *sdkPeer, bool) []byte {
	t.Helper()
	var loss drainPattern
	switch queue {
	case "multiclient":
		loss = retryMulti
	case "drain":
		loss = retryDrain
	default:
		t.Fatal("unknown loss boundary")
	}
	writeSDKResult(t, map[string]string{"Source": sender.control, "Destination": receiver.control})

	// Each leg waits for a new .NET write. Never synthesize an ACK or retry.
	ids := make(map[string]bool)
	return func(from, to *sdkPeer, drop bool) []byte {
		t.Helper()
		frame, sent := from.sendTo(t, to, readSDKSend(t, input, to))
		if ids[string(sent.MessageId)] {
			t.Fatal("SDK reused a message ID")
		}
		ids[string(sent.MessageId)] = true
		result := sdkResult{SDKID: sent.MessageId}
		if drop {
			to.loseToSaturation(t, from, frame, sent, loss)
		} else {
			before := to.overflow
			result.Frame = checkRetryDelivery(t, to.drainLane, frame, from.addr, sent, &to.out, drainFrame(to.channel, from.addr, sent.Data))
			if to.overflow != before {
				t.Fatal("unexpected receive overflow")
			}
		}
		if len(from.sends.packet) != 0 || len(to.sends.packet) != 0 {
			t.Fatal("unexpected extra SDK write")
		}
		writeSDKResult(t, result)
		return sent.Data
	}
}

// The parent supplies protocol-v2 binary send frames, not a script of
// expected envelopes. Only the fixed synthetic receiver is valid here.
func readSDKSend(t *testing.T, input io.Reader, to *sdkPeer) []byte {
	t.Helper()
	dst := to.addr
	var header [16]byte
	if _, err := io.ReadFull(input, header[:]); err != nil {
		t.Fatal(err)
	}
	size := binary.LittleEndian.Uint32(header[10:])
	if size == 0 || size > 65536 || int(binary.LittleEndian.Uint16(header[6:])) != len(dst) {
		t.Fatal("invalid frame lengths")
	}
	frame := make([]byte, len(header)+len(dst)+int(size))
	copy(frame, header[:])
	if _, err := io.ReadFull(input, frame[len(header):]); err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(frame, sdkSendFrame(to.channel, dst, frame[len(header)+len(dst):])) {
		t.Fatal("expected a direct binary send to the SDK receiver on the selected lane")
	}
	return frame
}

// Frame is the actual receiver stdout record, absent after proven loss.
type sdkResult struct {
	SDKID []byte
	Frame []byte
}

func writeSDKResult(t *testing.T, result any) {
	t.Helper()
	if err := json.NewEncoder(os.Stdout).Encode(result); err != nil {
		t.Fatal(err)
	}
}
