package stdio

import (
	"bytes"
	"encoding/json"
	"io"
	"strings"
	"unicode/utf8"
)

// BeginDirectSend enters the SDK call synchronously. A non-nil wait settles
// that same call (not peer delivery) and must be interruptible by lane Close.
type DirectSender interface {
	BeginDirectSend(destination string, payload []byte, noReply bool) (wait func() error, err error)
}

func (b *bridge) directSend(c command, fields map[string]json.RawMessage, reject func(string) error) error {
	value, err := truthyJSONValue(fields["destination"])
	if err != nil {
		return reject("Invalid JSON")
	}
	dst, err := selectorText(value)
	if err != nil {
		return reject(err.Error()) // Fixed coercion error, not an SDK diagnostic.
	}
	dst = trimJSWhitespace(dst)
	if dst == "" {
		return reject("destination is required.")
	}
	if strings.ContainsRune(dst, utf8.RuneError) {
		if reason := destinationStringError(fields["destination"]); reason != "" {
			return reject(reason)
		}
	}
	payload, reason := decodeBase64Payload(fields["payloadBase64"])
	if reason != "" {
		return reject(reason)
	}
	if b.current == nil {
		return reject("Not connected.")
	}
	var channel string // Missing or non-string channels use control.
	_ = json.Unmarshal(fields["channel"], &channel)
	i := 0
	switch jsLowerForASCIIKeywords(trimJSWhitespace(channel)) {
	case "media":
		i = 1
	case "bulk":
		i = 2
	}
	lane, ok := b.current.lanes[i].(DirectSender)
	if !ok {
		return reject("Client method not available: send")
	}
	settled := func(err error) error {
		if err == nil {
			return b.emit(ack(c))
		}
		return reject("send failed.")
	}
	wait, err := lane.BeginDirectSend(dst, payload, true)
	if err != nil || wait == nil {
		return settled(err)
	}
	done := make(chan error, 1)
	go func() { done <- wait() }()
	for {
		select {
		case err := <-done:
			return settled(err)
		default:
		}
		select {
		case err := <-done:
			return settled(err)
		case <-b.out.failed:
			_ = b.closeSession()
			<-done
			return b.out.failure()
		case <-b.input.fallbackDeadline():
			// Replacement closes the old lane. Settle its send once, without replay.
			if err := b.input.startTLSFallback(); err != nil {
				<-done
				return err
			}
		case chunk := <-b.input.watch():
			if err := b.input.retain(chunk); err != nil {
				closeErr := b.closeSession()
				<-done
				if closeErr != nil {
					return closeErr
				}
				return err // EOF follows Run's ordinary shutdown path, without a send ACK.
			}
		}
	}
}

// selectorText joins array elements, but object keys and values never become
// destination text. Only inspect ambiguous string tokens that contribute.
func destinationStringError(raw json.RawMessage) string {
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.UseNumber()
	objects := 0
	for {
		start := dec.InputOffset()
		token, err := dec.Token()
		if err == io.EOF {
			return ""
		}
		if err != nil {
			return "Invalid JSON"
		}
		switch v := token.(type) {
		case json.Delim:
			if v == '{' {
				objects++
			} else if v == '}' {
				objects--
			}
		case string:
			if objects == 0 && strings.ContainsRune(v, utf8.RuneError) {
				original := bytes.TrimLeft(raw[start:dec.InputOffset()], " \r\n\t,")
				if !utf8.Valid(original) {
					return "destination contains invalid UTF-8."
				}
				encoded, _ := json.Marshal(v)
				if selectorKeyIdentity(v, original) != selectorKeyIdentity(v, encoded) {
					return "destination contains an unpaired surrogate."
				}
			}
		}
	}
}
