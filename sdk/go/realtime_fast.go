package terrascale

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
