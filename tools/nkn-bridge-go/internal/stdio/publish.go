package stdio

import (
	"encoding/base64"
	"encoding/json"
	"strconv"
	"unicode/utf16"
	"unicode/utf8"
)

// raw is an already-validated JSON token. Keep the token rather than a Go
// string: even an escaped, unpaired surrogate has a low byte in JavaScript.
func decodePublishPayload(raw json.RawMessage) ([]byte, string) {
	if len(raw) <= 2 || raw[0] != '"' {
		return nil, "payloadBase64 is required."
	}
	text := raw[1 : len(raw)-1]
	payload := make([]byte, 0, min(base64.RawStdEncoding.DecodedLen(len(text)), maxPayload+1))
	var acc uint16
	var bits uint
	// Buffer.from(text, "base64") accepts both alphabets, ignores non-digits
	// and stops at the first '='. Leftover bits never produce a byte.
	consume := func(c byte) bool {
		var digit byte
		switch {
		case c == '=':
			return false
		case c >= 'A' && c <= 'Z':
			digit = c - 'A'
		case c >= 'a' && c <= 'z':
			digit = c - 'a' + 26
		case c >= '0' && c <= '9':
			digit = c - '0' + 52
		case c == '+' || c == '-':
			digit = 62
		case c == '/' || c == '_':
			digit = 63
		default:
			return true
		}
		acc = acc<<6 | uint16(digit)
		bits += 6
		if bits >= 8 {
			bits -= 8
			payload = append(payload, byte(acc>>bits))
		}
		return len(payload) <= maxPayload
	}
	for len(text) > 0 {
		r, n := utf8.DecodeRune(text)
		text = text[n:]
		if r == '\\' {
			escape := text[0]
			text = text[1:]
			switch escape {
			case 'u':
				unit, _ := strconv.ParseUint(string(text[:4]), 16, 16) // JSON guarantees four hex digits.
				r, text = rune(unit), text[4:]
			case '/':
				r = '/'
			default:
				continue // Other JSON escapes represent whitespace, a quote or a backslash.
			}
		}
		if r > 0xffff {
			hi, lo := utf16.EncodeRune(r)
			if !consume(byte(hi)) || !consume(byte(lo)) {
				break
			}
		} else if !consume(byte(r)) {
			break
		}
	}
	if len(payload) > maxPayload {
		return nil, "payload too large"
	}
	return payload, ""
}
