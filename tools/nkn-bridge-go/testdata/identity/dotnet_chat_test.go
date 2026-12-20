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
	var loss drainPattern
	boundary := os.Getenv("NLINK_FIXTURE_CHAT_LOSS")
	if boundary == "" {
		t.Skip("requires the .NET chat sender")
	}
	queue, loseACK := strings.CutPrefix(boundary, "ack-")
	var loseAllACKs bool
	if loseACK {
		queue, loseAllACKs = strings.CutPrefix(queue, "all-")
	}
	switch queue {
	case "multiclient":
		loss = retryMulti
	case "drain":
		loss = retryDrain
	default:
		t.Fatal("unknown chat loss boundary")
	}
	synctest.Test(t, func(t *testing.T) {
		helper, host := controlPair(t)
		writeChatResult(t, map[string]string{"Source": helper.addr, "Destination": host.addr})

		// Each leg waits for a new .NET write. Never synthesize an ACK or retry.
		ids := make(map[string]bool)
		relay := func(from, to *controlPeer, drop bool) []byte {
			t.Helper()
			frame, sent := from.sendTo(t, to, readChatSend(t, to.addr))
			if ids[string(sent.MessageId)] {
				t.Fatal("SDK reused a message ID")
			}
			ids[string(sent.MessageId)] = true
			result := chatResult{SDKID: sent.MessageId}
			if drop {
				to.loseToSaturation(t, from, frame, sent, loss)
			} else {
				before := to.overflow
				result.Frame = checkRetryDelivery(t, to.drainLane, frame, from.addr, sent, &to.out, drainFrame(0, from.addr, sent.Data))
				if to.overflow != before {
					t.Fatal("unexpected receive overflow")
				}
			}
			if len(from.sends.packet) != 0 || len(to.sends.packet) != 0 {
				t.Fatal("unexpected extra SDK write")
			}
			writeChatResult(t, result)
			return sent.Data
		}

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

// The parent supplies protocol-v2 binary control frames, not a script of
// expected envelopes. Only the fixed synthetic receiver is valid here.
func readChatSend(t *testing.T, dst string) []byte {
	t.Helper()
	var header [16]byte
	if _, err := io.ReadFull(os.Stdin, header[:]); err != nil {
		t.Fatal(err)
	}
	size := binary.LittleEndian.Uint32(header[10:])
	if size == 0 || size > 65536 || int(binary.LittleEndian.Uint16(header[6:])) != len(dst) {
		t.Fatal("invalid chat frame lengths")
	}
	frame := make([]byte, len(header)+len(dst)+int(size))
	copy(frame, header[:])
	if _, err := io.ReadFull(os.Stdin, frame[len(header):]); err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(frame, controlSendFrame(dst, frame[len(header)+len(dst):])) {
		t.Fatal("expected a direct binary control send to the SDK receiver")
	}
	return frame
}

// Frame is the actual receiver stdout record, absent after proven loss.
type chatResult struct {
	SDKID []byte
	Frame []byte
}

func writeChatResult(t *testing.T, result any) {
	t.Helper()
	if err := json.NewEncoder(os.Stdout).Encode(result); err != nil {
		t.Fatal(err)
	}
}
