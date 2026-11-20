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
				out := writeFunc(func(p []byte) (int, error) {
					if bytes.Contains(p, []byte(`"event":"bridge_transport_health_summary"`)) {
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
				send(0, "loopback.fixture", 0)
				send(1, "loopback.fixture", 1)
				send(2, "loopback.fixture", 2)
				send(1, "reject", 99)
				time.Sleep(1999 * time.Millisecond)
				synctest.Wait()
				if len(windows) != 0 {
					t.Fatal("transport health emitted before its first two-second tick")
				}
				for i, expected := range []int{3, 0} {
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
					} else if len(windows) != i+1 || windows[i]["sample_window_ms"] != float64(2000) ||
						windows[i]["frames_sent_since_last"] != float64(expected) || len(windows[i]) != 3 {
						t.Fatalf("window %d: want only event, 2000 ms and %d successful frames; got %v", i+1, expected, windows)
					}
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
