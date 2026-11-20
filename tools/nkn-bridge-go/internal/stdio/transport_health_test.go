package stdio

import (
	"bytes"
	"encoding/json"
	"io"
	"slices"
	"testing"
	"testing/synctest"
	"time"
)

func TestFixtureTransportHealthCountsSettledFramesAcrossLanes(t *testing.T) {
	testFixtureTransportHealth(t, false)
}

func TestFixtureTransportHealthCountsInjectedReceivesWithoutSending(t *testing.T) {
	testFixtureTransportHealth(t, true)
}

func testFixtureTransportHealth(t *testing.T, receiveOnly bool) {
	t.Helper()
	for _, mode := range []string{"1", ""} {
		name := "enabled"
		if mode == "" {
			name = "default"
		}
		t.Run(name, func(t *testing.T) {
			t.Setenv("NLINK_FIXTURE_TRANSPORT_HEALTH", mode)
			synctest.Test(t, func(t *testing.T) {
				reader, input := io.Pipe()
				var control, bulk recordingLane
				var media rejectingMediaLane
				var diag bytes.Buffer
				var windows []record
				var published [3]int
				out := writeFunc(func(p []byte) (int, error) {
					if p[0] == 0 {
						published[p[3]]++
					} else if bytes.Contains(p, []byte(`"event":"bridge_transport_health_summary"`)) {
						var w record
						if err := json.Unmarshal(p, &w); err != nil {
							return 0, err
						}
						windows = append(windows, w)
					}
					return len(p), nil
				})
				done := make(chan error, 1)
				go func() {
					done <- Run(reader, out, bufferSink{&diag}, func(id string) Lane {
						switch id {
						case "peer-media":
							return &media
						case "peer-bulk":
							return &bulk
						default:
							return &control
						}
					})
				}()
				defer func() { input.Close(); requireOK(t, <-done) }()
				_, err := io.WriteString(input, "{\"cmd\":\"connect\",\"identifier\":\"peer\"}\n")
				requireOK(t, err)
				send := func(channel byte, dst string, value byte) {
					frame := sendFrameTo(dst, []byte{value})
					frame[3] = channel
					_, err := input.Write(frame)
					requireOK(t, err)
					synctest.Wait()
				}
				wantSent := 3
				wantReceived := [4][2]int{{}, {1, 1}, {}, {1, 1}} // Only the successful media fake echoes this send.
				if receiveOnly {
					synctest.Wait() // All three Start callbacks are installed.
					lanes := []*recordingLane{&control, &media.recordingLane, &bulk}
					for i, payloads := range [][][]byte{{{0, 255}}, {{1}, {2, 3}}, {{4}, {5}, {6, 7, 8}}} {
						for _, p := range payloads {
							requireOK(t, lanes[i].message("health-receive.fixture", "", p))
						}
					}
					wantSent = 0
					wantReceived = [4][2]int{{1, 2}, {2, 3}, {3, 5}, {6, 10}}
				} else {
					send(0, "loopback.fixture", 0)
					send(1, "loopback.fixture", 1)
					send(2, "loopback.fixture", 2)
					send(1, "reject", 99)
				}
				time.Sleep(1999 * time.Millisecond)
				synctest.Wait()
				if len(windows) != 0 {
					t.Fatal("transport health emitted before its first two-second tick")
				}
				for i, expected := range []int{wantSent, 0} {
					delay := 2 * time.Second
					if i == 0 {
						delay = time.Millisecond
					}
					time.Sleep(delay) // Virtual time only: no IPC or SDK sends.
					synctest.Wait()
					if mode == "" {
						if len(windows) != 0 {
							t.Fatalf("default fixture published partial health: %v", windows)
						}
						continue
					}
					if len(windows) != i+1 || windows[i]["sample_window_ms"] != float64(2000) ||
						windows[i]["frames_sent_since_last"] != float64(expected) || len(windows[i]) != 11 {
						t.Fatalf("window %d: want 2000 ms, %d successful sends and eight receive fields; got %v", i+1, expected, windows)
					}
					for j, lane := range []string{"control", "media", "bulk", "total"} {
						want := wantReceived[j]
						if i == 1 {
							want = [2]int{}
						}
						w := windows[i]
						if w[lane+"_messages_received_since_last"] != float64(want[0]) || w[lane+"_bytes_received_since_last"] != float64(want[1]) {
							t.Fatalf("window %d, %s: want %d messages / %d bytes; got %v", i+1, lane, want[0], want[1], w)
						}
					}
				}
				if receiveOnly {
					if published != [3]int{1, 2, 3} || len(control.sent)+len(media.sent)+len(bulk.sent) != 0 || diag.Len() != 0 {
						t.Fatalf("receive-only: published %v, SDK sends %v/%v/%v; stderr %q", published, control.sent, media.sent, bulk.sent, &diag)
					}
					return
				}
				if !slices.EqualFunc(control.sent, [][]byte{{0}}, bytes.Equal) ||
					!slices.EqualFunc(media.sent, [][]byte{{1}, {99}}, bytes.Equal) ||
					!slices.EqualFunc(bulk.sent, [][]byte{{2}}, bytes.Equal) ||
					diag.String() != "ScreenShare queue send failed: send rejected.\n" {
					t.Fatalf("SDK calls control/media/bulk %v/%v/%v; stderr %q", control.sent, media.sent, bulk.sent, &diag)
				}
			})
		})
	}
}
