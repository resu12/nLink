// Package stdio implements the first, offline slice of the regular bridge protocol.
package stdio

import (
	"bufio"
	"bytes"
	"encoding/json"
	"io"
	"regexp"
	"strings"
	"time"
)

// Lane callbacks in the offline driver are delivered on the command loop.
// A future concurrent SDK adapter must marshal callbacks onto that same owner.
type Lane interface {
	Start(ready func(address string) error, message func(source, topic string, data []byte) error) error
	Subscribe(topic string) error
	Send(destination string, data []byte) error
	Close()
}

var channels = [...]string{"control", "media", "bulk"}

type session struct {
	lanes     [3]Lane
	addresses [3]string
	ready     bool
}

type bridge struct {
	out     io.Writer
	newLane func(identifier string) Lane
	current *session
}

type command struct {
	Cmd, Identifier, ConnectID, Topic string
	ID, Protocol                      json.RawMessage
}

type record = map[string]any

const maxJSONLine = 256 * 1024

// Node's oversize diagnostic inspects at most 4096 UTF-16 code units, not
// a complete JSON object. Numeric request IDs are strings in this error only.
var (
	previewID  = regexp.MustCompile(`"id"\s*:\s*(?:"([^"]*)"|(-?[0-9]+))`)
	previewCmd = regexp.MustCompile(`"(?:cmd|command)"\s*:\s*"([^"]*)"`)
)

func oversizedLineError(prefix []byte) record {
	units := 0
	for i, r := range string(prefix) {
		if units >= 4096 {
			prefix = prefix[:i]
			break
		}
		units++
		if r > 0xffff {
			units++
		}
	}
	id, cmd := "", "<unknown>"
	if m := previewID.FindSubmatch(prefix); m != nil {
		id = string(m[1])
		if m[2] != nil {
			id = string(m[2])
		}
	}
	if m := previewCmd.FindSubmatch(prefix); m != nil && len(m[1]) != 0 {
		cmd = string(m[1])
	}
	return record{"event": "error", "id": id, "cmd": cmd, "reason": "line too large"}
}

// Inspect each available chunk before asking the pipe for more. With LF we
// know the record boundary. Without LF, crossing the limit discards the
// entire currently buffered fragment and reports immediately (as Node does).
func (b *bridge) readCommand(r *bufio.Reader) (bool, error) {
	var line []byte
	for {
		if _, err := r.Peek(1); err != nil {
			return false, err
		}
		chunk, _ := r.Peek(r.Buffered())
		end := bytes.IndexByte(chunk, '\n')
		terminated := end >= 0
		if !terminated {
			end = len(chunk)
		}
		left := maxJSONLine - len(line)
		consume := end
		if terminated {
			consume++
		}
		line = append(line, chunk[:min(end, left)]...)
		_, _ = r.Discard(consume)
		if end > left {
			return false, b.emit(oversizedLineError(line))
		}
		if terminated {
			return b.dispatch(bytes.TrimSpace(line))
		}
	}
}

func (b *bridge) emit(r record) error { return json.NewEncoder(b.out).Encode(r) }

func (b *bridge) closeSession() {
	s := b.current
	b.current = nil // Invalidate before Close: a retiring lane can still call back.
	if s != nil {
		for _, lane := range s.lanes {
			lane.Close()
		}
	}
}

func (b *bridge) connect(c command) error {
	b.closeSession()
	s := new(session)
	b.current = s
	base := strings.TrimSpace(c.Identifier)
	for i, name := range channels {
		id := base
		if i != 0 {
			if id == "" {
				id = "nlink"
			}
			if strings.HasSuffix(strings.ToLower(id), "-"+name) {
				id += "-" + name + "-client"
			} else {
				id += "-" + name
			}
		}
		s.lanes[i] = b.newLane(id)
	}
	if err := b.emit(ack(c)); err != nil {
		return err
	}
	for i, lane := range s.lanes {
		err := lane.Start(func(address string) error {
			if b.current != s || s.ready || address == "" {
				return nil
			}
			s.addresses[i] = address
			for _, a := range s.addresses {
				if a == "" {
					return nil
				}
			}
			s.ready = true
			r := record{"event": "ready", "protocol": 2, "channels": channels,
				"address": s.addresses[0], "controlAddress": s.addresses[0],
				"mediaAddress": s.addresses[1], "bulkAddress": s.addresses[2]}
			if c.ConnectID != "" {
				r["connectId"] = c.ConnectID
			}
			return b.emit(r)
		}, func(source, topic string, data []byte) error {
			if b.current != s {
				return nil
			}
			return writeMessage(b.out, byte(i), source, topic, data)
		})
		if err != nil {
			return err
		}
	}
	return nil
}

func ack(c command) record { return record{"event": "ok", "id": c.ID, "cmd": c.Cmd} }

func (b *bridge) dispatch(line []byte) (stop bool, err error) {
	var c command
	if err := json.Unmarshal(line, &c); err != nil {
		return false, b.emit(record{"event": "error", "id": nil, "cmd": nil, "reason": "Invalid JSON"})
	}
	reject := func(reason string) error {
		return b.emit(record{"event": "error", "id": c.ID, "cmd": c.Cmd, "reason": reason})
	}
	switch c.Cmd {
	case "hello":
		if string(c.Protocol) != "2" {
			return false, reject("Unsupported protocol: " + string(c.Protocol))
		}
		return false, b.emit(record{"event": "hello_ok", "id": c.ID, "protocol": 2, "channels": channels, "sdk": "go-stdio-fixture"})
	case "ping":
		return false, b.emit(record{"type": "pong", "id": c.ID, "ts": time.Now().UnixMilli()})
	case "connect":
		return false, b.connect(c)
	case "subscribe":
		topic := strings.TrimSpace(c.Topic)
		if topic == "" {
			return false, reject("topic is required.")
		}
		if b.current == nil {
			return false, reject("Not connected.")
		}
		if err := b.current.lanes[0].Subscribe(topic); err != nil {
			return false, reject("subscribe failed.")
		}
		return false, b.emit(ack(c))
	case "shutdown":
		return true, nil
	default:
		return false, reject("Unsupported cmd: " + c.Cmd)
	}
}

// Run owns stdin and stdout until shutdown or EOF. An incomplete final record
// is not a command. No credentials or real SDK are used by the fixture.
func Run(in io.Reader, out, diagnostics io.Writer, newLane func(string) Lane) error {
	b := &bridge{out: out, newLane: newLane}
	defer b.closeSession()
	r := bufio.NewReaderSize(in, 64*1024)
	for {
		first, err := r.Peek(1)
		if err == io.EOF {
			break
		}
		if err != nil {
			return err
		}
		switch first[0] {
		case 0:
			if err := b.readSend(r, diagnostics); err != nil {
				if err == io.EOF || err == io.ErrUnexpectedEOF {
					break
				}
				return err
			}
			continue
		case ' ', '\r', '\n', '\t':
			_, _ = r.Discard(1)
			continue
		default:
			stop, err := b.readCommand(r)
			if err == io.EOF {
				break
			}
			if err != nil {
				return err
			}
			if !stop {
				continue
			}
		}
		break
	}
	b.closeSession()
	return b.emit(record{"event": "disconnected", "reason": "shutdown"})
}
