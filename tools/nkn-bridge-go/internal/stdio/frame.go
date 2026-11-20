package stdio

import (
	"bufio"
	"encoding/binary"
	"errors"
	"io"
	"strconv"
	"strings"
	"unicode"
)

const maxPayload = 64 * 1024

func trimJSWhitespace(s string) string {
	return strings.TrimFunc(s, func(r rune) bool {
		// JavaScript String.trim includes BOM but excludes NEXT LINE.
		return r == '\uFEFF' || (r != '\u0085' && unicode.IsSpace(r))
	})
}

func writeMessage(w io.Writer, lane byte, source, topic string, payload []byte, observed int64) error {
	secondary := topic
	if observed > 0 {
		secondary = "ver=4;b=" + strconv.FormatInt(observed, 10)
	}
	if len(source) > 65535 || len(secondary) > 65535 || len(payload) > maxPayload {
		return errors.New("message exceeds protocol v2 limits")
	}
	frame := make([]byte, 16+len(source)+len(secondary)+len(payload))
	frame[1], frame[2], frame[3] = 2, 2, lane
	if topic != "" {
		frame[4] = 1
	}
	binary.LittleEndian.PutUint16(frame[6:], uint16(len(source)))
	binary.LittleEndian.PutUint16(frame[8:], uint16(len(secondary)))
	binary.LittleEndian.PutUint32(frame[10:], uint32(len(payload)))
	pos := 16 + copy(frame[16:], source)
	pos += copy(frame[pos:], secondary)
	copy(frame[pos:], payload)
	_, err := w.Write(frame)
	return err
}

func (b *bridge) readSend(r *bufio.Reader) error {
	var h [16]byte
	if _, err := io.ReadFull(r, h[:]); err != nil {
		return err
	}
	if h[1] != 2 {
		// Its length fields are not trustworthy. Drop only bytes we already
		// read alongside the header; do not pull the next write off the pipe.
		_, _ = r.Discard(r.Buffered())
		b.input.discardBuffered(false) // A bad binary header has no trustworthy boundary.
		return b.diagnostic("Invalid binary stdin frame header: Unsupported binary frame protocol: %d\n", h[1])
	}
	dst := int(binary.LittleEndian.Uint16(h[6:]))
	offset := dst + int(binary.LittleEndian.Uint16(h[8:]))
	size := binary.LittleEndian.Uint32(h[10:])
	if size > maxPayload {
		// Discard the declared body without allocating it, then resume at a frame boundary.
		if _, err := io.CopyN(io.Discard, r, int64(offset)+int64(size)); err != nil {
			return err
		}
		return b.diagnostic("Binary frame failed: binary send payload too large.\n")
	}
	body := make([]byte, offset+int(size))
	if _, err := io.ReadFull(r, body); err != nil {
		return err
	}
	if err := b.out.failure(); err != nil {
		return err // The interrupted read may still have supplied the final byte.
	}
	destination := trimJSWhitespace(string(body[:dst]))
	if h[2] == 1 && destination == "" {
		return b.diagnostic("Binary frame failed (1): binary send destination is required.\n")
	}
	if h[2] != 1 || h[3] >= byte(len(channels)) || b.current == nil {
		return b.diagnostic("Binary frame failed: invalid or unconnected send.\n")
	}
	if h[3] == 1 {
		return b.enqueueMedia(b.current, destination, body[offset:])
	}
	if h[3] == 2 {
		if b.current.bulk != nil {
			return b.enqueueBulk(b.current, destination, body[offset:])
		}
		switch destination {
		case "hold-bulk.fixture", "hold-bulk-1.fixture", "hold-bulk-2.fixture", "hold-bulk-3.fixture", "hold-bulk-4.fixture":
			// The fixture release arrives on this same stdin loop.
			return b.diagnostic("Binary frame failed: bulk fixture hold requires a bulk send policy.\n")
		}
	}
	err := awaitSend(b.current.lanes[h[3]].BeginSend(destination, body[offset:]))
	if outputErr := b.out.failure(); outputErr != nil {
		return outputErr
	}
	if err != nil {
		// A rejected binary send is diagnostic, not delivery or a session disconnect.
		return b.diagnostic("Binary frame failed: send rejected.\n")
	}
	return nil
}
