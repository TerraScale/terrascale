package terrascale

import (
	"encoding/json"
	"math"
	"strconv"
	"strings"
)

var rtEventKeys = [...]string{"eventType", "lastEventId", "seq", "hlc", "opId", "originNode", "database", "collection", "documentId", "document", "timestamp", "reason", "documentOmitted"}

type rtStrings struct {
	eventType  string
	originNode string
	database   string
	collection string
}

func rtFastWireEvent[T any](data []byte, w *rtWireEvent[T], cache *rtStrings) bool {
	if cache == nil {
		cache = new(rtStrings)
	}
	p := fastJSON{b: data}
	var seen uint16
	ok := p.membersRaw(func(key []byte) bool {
		idx := rtEventKeyIndex(key)
		if idx < 0 {
			if _, known := knownJSONKey(string(key), rtEventKeys[:]...); !known {
				return false
			}
			return p.skip(1)
		}
		bit := uint16(1) << idx
		if seen&bit != 0 {
			return false
		}
		seen |= bit
		name := rtEventKeys[idx]
		var target, last *string
		switch name {
		case "seq", "hlc":
			start := p.i
			if !p.skip(1) {
				return false
			}
			if name == "seq" {
				w.Seq = data[start:p.i]
			} else {
				w.HLC = data[start:p.i]
			}
			return true
		case "document":
			if p.peek() == 'n' {
				_, ok := p.literal("null", nil)
				return ok
			}
			start := p.i
			return p.skip(1) && rtDecodeDocument(data[start:p.i], &w.Document)
		case "eventType":
			target, last = &w.EventType, &cache.eventType
		case "lastEventId":
			target = &w.LastEventID
		case "opId":
			target = &w.OpID
		case "originNode":
			target, last = &w.OriginNode, &cache.originNode
		case "database":
			target, last = &w.Database, &cache.database
		case "collection":
			target, last = &w.Collection, &cache.collection
		case "documentId":
			target = &w.DocumentID
		case "timestamp":
			target = &w.Timestamp
		case "reason":
			target = &w.Reason
		case "documentOmitted":
			if p.peek() == 'n' {
				_, ok := p.literal("null", nil)
				return ok
			}
			target = &w.Omitted
		}
		var s string
		var ok bool
		if last != nil {
			s, ok = p.textCached(last)
		} else {
			s, ok = p.text()
		}
		*target = s
		return ok
	})
	return ok && p.done()
}

func rtEventKeyIndex(key []byte) int {
	switch string(key) {
	case "eventType":
		return 0
	case "lastEventId":
		return 1
	case "seq":
		return 2
	case "hlc":
		return 3
	case "opId":
		return 4
	case "originNode":
		return 5
	case "database":
		return 6
	case "collection":
		return 7
	case "documentId":
		return 8
	case "document":
		return 9
	case "timestamp":
		return 10
	case "reason":
		return 11
	case "documentOmitted":
		return 12
	}
	return -1
}

func rtDecodeDocument[T any](raw []byte, dst **T) bool {
	if m, isDocument := any(dst).(**Document); isDocument {
		if raw[0] != '{' {
			return false
		}
		p := fastJSON{b: raw}
		v, ok := p.object(1)
		if !ok || !p.done() {
			return false
		}
		doc := Document(v.(map[string]any))
		*m = &doc
		return true
	}
	if doc, ok := fastUnmarshal[T](raw); ok {
		*dst = doc
		return true
	}
	var doc *T
	if unmarshalExact(raw, &doc) != nil {
		return false
	}
	*dst = doc
	return true
}

type parsedEventID struct {
	NodeID       string
	RestoreEpoch int64
	Seq          string
	HLC          string
}

func parseEventID(eventID string) (parsedEventID, bool) {
	text := eventID
	if n := len(text); n == 0 || text[0] <= ' ' || text[0] >= 0x7f || text[n-1] <= ' ' || text[n-1] >= 0x7f {
		text = strings.TrimFunc(eventID, rtIsJSSpace)
	}
	c3 := strings.LastIndexByte(text, ':')
	if c3 < 0 {
		if !rtDigits(text) {
			return parsedEventID{}, false
		}
		return parsedEventID{Seq: text}, true
	}
	c2 := strings.LastIndexByte(text[:c3], ':')
	if c2 < 0 {
		seq, hlc := text[:c3], text[c3+1:]
		if !rtDigits(seq) || !rtDigits(hlc) {
			return parsedEventID{}, false
		}
		return parsedEventID{Seq: seq, HLC: hlc}, true
	}
	c1 := strings.LastIndexByte(text[:c2], ':')
	if c1 < 0 {
		return parsedEventID{}, false
	}
	nodeID, epoch, seq, hlc := text[:c1], text[c1+1:c2], text[c2+1:c3], text[c3+1:]
	if nodeID == "" || !rtDigits(epoch) || !rtDigits(seq) || !rtDigits(hlc) {
		return parsedEventID{}, false
	}
	return parsedEventID{NodeID: nodeID, RestoreEpoch: rtParseInt(epoch), Seq: seq, HLC: hlc}, true
}

func rtIsJSSpace(r rune) bool {
	switch r {
	case ' ', '\t', '\n', '\v', '\f', '\r':
		return true
	}
	return r > 0x7f && isUnicodeSpace(r)
}

func rtDigits(s string) bool {
	if s == "" {
		return false
	}
	for i := 0; i < len(s); i++ {
		if s[i] < '0' || s[i] > '9' {
			return false
		}
	}
	return true
}

func rtParseInt(s string) int64 {
	if n, err := strconv.ParseInt(s, 10, 64); err == nil {
		return n
	}
	f, err := strconv.ParseFloat(s, 64)
	if err != nil || math.IsNaN(f) {
		return 0
	}
	if f >= math.MaxInt64 {
		return math.MaxInt64
	}
	if f <= math.MinInt64 {
		return math.MinInt64
	}
	return int64(f)
}

func rtExactHLC(data []byte, raw json.RawMessage) string {
	if hlc, ok := rtTopLevelHLC(data); ok {
		return hlc
	}
	if len(raw) == 0 {
		return "0"
	}
	switch raw[0] {
	case 'n':
		return "0"
	case '"':
		return rawString(raw)
	case '{', '[':
		return ""
	}
	return string(raw)
}

func rtTopLevelHLC(data []byte) (string, bool) {
	depth := 0
	for i := 0; i < len(data); {
		switch data[i] {
		case '"':
			end := rtSkipString(data, i)
			if end < 0 {
				return "", false
			}
			if depth == 1 && end-i == 5 && data[i+1] == 'h' && data[i+2] == 'l' && data[i+3] == 'c' {
				colon := rtSkipSpace(data, end)
				if colon < len(data) && data[colon] == ':' {
					return rtHLCValue(data, rtSkipSpace(data, colon+1))
				}
			}
			i = end
			continue
		case '{', '[':
			depth++
		case '}', ']':
			depth--
		}
		i++
	}
	return "", false
}

func rtSkipString(data []byte, from int) int {
	for i := from + 1; i < len(data); i++ {
		switch data[i] {
		case '\\':
			i++
		case '"':
			return i + 1
		}
	}
	return -1
}

func rtHLCValue(data []byte, at int) (string, bool) {
	quoted := at < len(data) && data[at] == '"'
	start := at
	if quoted {
		start++
	}
	end := rtDigitsEnd(data, start)
	if end == start || (quoted && (end >= len(data) || data[end] != '"')) {
		return "", false
	}
	return string(data[start:end]), true
}

func rtSkipSpace(data []byte, i int) int {
	for i < len(data) {
		switch data[i] {
		case ' ', '\t', '\n', '\r':
			i++
			continue
		}
		break
	}
	return i
}

func rtDigitsEnd(data []byte, i int) int {
	for i < len(data) && data[i] >= '0' && data[i] <= '9' {
		i++
	}
	return i
}
