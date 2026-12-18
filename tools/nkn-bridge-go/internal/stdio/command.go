package stdio

import (
	"bytes"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"math"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"time"
	"unicode/utf16"
	"unicode/utf8"
)

var decimalIntegerPrefix = regexp.MustCompile(`^[+-]?[0-9]+`)

const badSeedSize = "bad seed size"

// Match decodeSeed on already-validated JSON tokens. Conflict takes precedence
// over either decoder, and decoder errors must not include input material.
func decodeFixtureSeed(rawHex, rawBase64 json.RawMessage) ([]byte, string) {
	h, _ := truthyJSONValue(rawHex)
	b, _ := truthyJSONValue(rawBase64)
	if h != nil && b != nil {
		return nil, "Provide only one of seedHex or seedBase64."
	}
	if h != nil {
		text, err := selectorText(h)
		if err != nil {
			return nil, "Cannot convert object to primitive value"
		}
		seed, err := hex.DecodeString(trimJSWhitespace(text))
		if err != nil || len(seed) == 0 {
			clear(seed)
			return nil, "seedHex must be even-length hex."
		}
		return seed, ""
	}
	if b == nil {
		return nil, ""
	}
	if rawBase64[0] != '"' {
		text, err := selectorText(b)
		if err != nil {
			return nil, "Cannot convert object to primitive value"
		}
		rawBase64, _ = json.Marshal(text)
	}
	// Reuse the fixture's Buffer.from(..., "base64") semantics.
	seed, reason := decodeBase64Payload(rawBase64)
	if reason == "payload too large" {
		return nil, badSeedSize
	}
	if len(seed) == 0 {
		return nil, "seedBase64 is empty or invalid."
	}
	return seed, ""
}

func rpcNumber(raw json.RawMessage, fallback float64) float64 {
	if string(raw) == "null" {
		return 0 // Node's Number(null) is zero, unlike an omitted field.
	}
	var value json.Number
	if json.Unmarshal(raw, &value) == nil {
		if n, err := value.Float64(); err == nil {
			return n
		}
	}
	return fallback
}

// Node reports Number(value) || null for the adapter's numeric preflight fields.
func preflightNumber(raw json.RawMessage) any {
	if n := rpcNumber(raw, 0); n != 0 {
		return n
	}
	return nil
}

func (c command) rpcCandidate(attempt int) (rpc, stage string, tls bool) {
	if len(c.healthRPCs) == 0 {
		return "", "none", false
	}
	rpc = c.healthRPCs[attempt/2]
	if attempt == 0 {
		return rpc, "initial", false
	}
	if attempt%2 == 1 {
		return rpc, "tls_fallback", true
	}
	return rpc, "fallback", false
}

func (c command) rpcProgress(event string, attempt int) record {
	rpc, stage, tls := c.rpcCandidate(attempt)
	r := record{"event": event, "connectId": c.rpcPreflight["connectId"], "rpc": rpc,
		"stage": stage, "tls": 0, "ts": time.Now().UnixMilli()}
	if tls {
		r["tls"] = 1
	}
	if event == "rpc_fallback_attempt" {
		r["fallbackDelayMs"] = c.fixtureFallbackDelay.Milliseconds()
	}
	return r
}

// Match normalizeBulkSendConcurrency: decimal parseInt, default if not finite, clamp to 1..8.
func connectBulkSlots(raw json.RawMessage) (int, error) {
	if len(raw) == 0 {
		return defaultFanoutSlots, nil
	}
	var value any
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.UseNumber()
	if err := dec.Decode(&value); err != nil {
		return 0, err
	}
	text, err := selectorText(value)
	if err != nil {
		return 0, err
	}
	prefix := decimalIntegerPrefix.FindString(trimJSWhitespace(text))
	n, err := strconv.ParseFloat(prefix, 64)
	if err != nil {
		return defaultFanoutSlots, nil
	}
	return int(max(1, min(n, maxBulkSlots))), nil
}

// Node dispatches String(cmd || command || type || ”).trim(), but echoes
// only cmd || command || null. A truthy value that trims to empty still wins.
func selectCommand(fields map[string]json.RawMessage) (string, any, error) {
	for _, key := range [...]string{"cmd", "command", "type"} {
		raw := fields[key]
		value, err := truthyJSONValue(raw)
		if err != nil {
			return "", nil, err
		}
		if value == nil {
			continue
		}
		var label any
		if key != "type" {
			label = selectorReplyLabel(raw)
		}
		name, err := selectorText(value)
		return trimJSWhitespace(name), label, err
	}
	return "", nil, nil
}

// Implements the JSON portion of JavaScript's value || fallback.
func truthyJSONValue(raw json.RawMessage) (any, error) {
	if raw == nil {
		return nil, nil
	}
	var value any
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.UseNumber()
	if err := dec.Decode(&value); err != nil {
		return nil, err
	}
	switch v := value.(type) {
	case bool, string:
		if v == false || v == "" {
			return nil, nil
		}
	case json.Number:
		if n, _ := v.Float64(); n == 0 {
			return nil, nil
		}
	}
	return value, nil
}

// Build the reply from the already-validated label. Keep string tokens raw:
// decoding and re-encoding a lone surrogate would replace it with U+FFFD.
func selectorReplyLabel(raw json.RawMessage) json.RawMessage {
	if raw[0] == '"' || raw[0] == 't' {
		return raw // Ordinary command string or true.
	}
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.UseNumber()
	var out bytes.Buffer
	readSelectorLabel(dec, raw).writeTo(&out)
	return out.Bytes()
}

type labelPart struct {
	key, token []byte
	children   []labelPart
	index      uint32
}

func readSelectorLabel(dec *json.Decoder, raw []byte) labelPart {
	start := dec.InputOffset()
	token, _ := dec.Token()
	part := labelPart{token: bytes.TrimLeft(raw[start:dec.InputOffset()], " \n\r\t,:")}
	switch v := token.(type) {
	case json.Number:
		text := selectorNumberText(v)
		if text == "Infinity" || text == "-Infinity" {
			text = "null"
		}
		part.token = []byte(text)
	case json.Delim:
		var positions map[string]int
		hasIndex := false
		if v == '{' {
			positions = make(map[string]int)
		}
		for dec.More() {
			if v == '[' {
				part.children = append(part.children, readSelectorLabel(dec, raw))
				continue
			}
			start = dec.InputOffset()
			name, _ := dec.Token()
			key := bytes.TrimLeft(raw[start:dec.InputOffset()], " \n\r\t,")
			nameText := name.(string)
			id := selectorKeyIdentity(nameText, key)
			child := readSelectorLabel(dec, raw)
			child.index = math.MaxUint32
			if len(nameText) > 0 && nameText[0] >= '0' && nameText[0] <= '9' && (len(nameText) == 1 || nameText[0] != '0') {
				if n, err := strconv.ParseUint(nameText, 10, 32); err == nil && n < math.MaxUint32 {
					child.index = uint32(n)
					hasIndex = true
				}
			}
			if i, found := positions[id]; found {
				child.key = part.children[i].key
				part.children[i] = child // Last value, first position.
			} else {
				positions[id] = len(part.children)
				child.key = key
				part.children = append(part.children, child)
			}
		}
		_, _ = dec.Token() // Closing delimiter.
		if hasIndex {
			// JavaScript enumerates array-index names before insertion-ordered names.
			sort.SliceStable(part.children, func(i, j int) bool { return part.children[i].index < part.children[j].index })
		}
	}
	return part
}

func (p labelPart) writeTo(out *bytes.Buffer) {
	out.Write(p.token)
	for i, child := range p.children {
		if i > 0 {
			out.WriteByte(',')
		}
		if child.key != nil {
			out.Write(child.key)
			out.WriteByte(':')
		}
		child.writeTo(out)
	}
	switch p.token[0] {
	case '[':
		out.WriteByte(']')
	case '{':
		out.WriteByte('}')
	}
}

// The decoder maps lone surrogates to U+FFFD. For ambiguous names, compare
// original UTF-16 units so two different JavaScript keys cannot become one.
func selectorKeyIdentity(decoded string, raw []byte) string {
	if !strings.ContainsRune(decoded, utf8.RuneError) {
		return decoded
	}
	units := []byte{0xff} // Outside the UTF-8 namespace of the fast path.
	for s := string(raw[1 : len(raw)-1]); s != ""; {
		var r rune
		switch {
		case strings.HasPrefix(s, "\\u"):
			n, _ := strconv.ParseUint(s[2:6], 16, 16)
			r, s = rune(n), s[6:]
		case strings.HasPrefix(s, "\\/"):
			r, s = '/', s[2:]
		default:
			r, _, s, _ = strconv.UnquoteChar(s, '"')
		}
		if r > 0xffff {
			hi, lo := utf16.EncodeRune(r)
			units = binary.LittleEndian.AppendUint16(units, uint16(hi))
			r = lo
		}
		units = binary.LittleEndian.AppendUint16(units, uint16(r))
	}
	return string(units)
}

func selectorNumberText(value json.Number) string {
	n, _ := value.Float64() // JSON.parse rounds to a double, including overflow.
	switch {
	case n == 0:
		return "0"
	case math.IsInf(n, 1):
		return "Infinity"
	case math.IsInf(n, -1):
		return "-Infinity"
	}
	s, _ := json.Marshal(n)
	return string(s)
}

// Coerce JSON selector values, including array join, without invoking code.
func selectorText(value any) (string, error) {
	switch v := value.(type) {
	case string:
		return v, nil
	case []any:
		parts := make([]string, len(v))
		for i, item := range v {
			s, err := selectorText(item)
			if err != nil {
				return "", err
			}
			parts[i] = s
		}
		return strings.Join(parts, ","), nil
	case map[string]any:
		if _, shadowsMethod := v["toString"]; shadowsMethod {
			return "", errors.New("Cannot convert object to primitive value")
		}
		return "[object Object]", nil
	case json.Number:
		return selectorNumberText(v), nil
	case bool:
		if v {
			return "true", nil
		}
		return "false", nil
	default:
		return "", nil // null is an empty element in Array.join.
	}
}
