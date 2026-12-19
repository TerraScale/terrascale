package terrascale

import (
	"encoding/json"
	"sync/atomic"
)

const (
	internSlots  = 4096
	internMaxLen = 32
)

var internTable [internSlots]atomic.Pointer[string]

func internBytes(b []byte) string {
	if len(b) == 0 {
		return ""
	}
	if len(b) > internMaxLen {
		return string(b)
	}
	h := uint32(2166136261)
	for _, c := range b {
		h = (h ^ uint32(c)) * 16777619
	}
	slot := &internTable[(h^h>>16)&(internSlots-1)]
	if p := slot.Load(); p != nil && *p == string(b) {
		return *p
	}
	s := string(b)
	slot.Store(&s)
	return s
}

func (p *fastJSON) eat(c byte) bool {
	if p.i < len(p.b) && p.b[p.i] == c {
		p.i++
		return true
	}
	p.space()
	if p.i < len(p.b) && p.b[p.i] == c {
		p.i++
		return true
	}
	return false
}

func (p *fastJSON) peek() byte {
	p.space()
	if p.i < len(p.b) {
		return p.b[p.i]
	}
	return 0
}

func (p *fastJSON) text() (string, bool) {
	if p.peek() != '"' {
		return "", false
	}
	return p.str()
}

func (p *fastJSON) textCached(last *string) (string, bool) {
	if p.peek() != '"' {
		return "", false
	}
	start := p.i + 1
	for j := start; j < len(p.b) && j-start <= len(*last); j++ {
		c := p.b[j]
		if c == '"' {
			if string(p.b[start:j]) == *last {
				p.i = j + 1
				return *last, true
			}
			break
		}
		if c == '\\' || c < 0x20 || c >= 0x80 {
			break
		}
	}
	s, ok := p.str()
	if ok {
		*last = s
	}
	return s, ok
}

func (p *fastJSON) done() bool {
	p.space()
	return p.i == len(p.b)
}

func (p *fastJSON) list(item func() bool) bool {
	if !p.eat('[') {
		return false
	}
	if p.eat(']') {
		return true
	}
	for {
		p.space()
		if !item() {
			return false
		}
		if p.eat(',') {
			continue
		}
		return p.eat(']')
	}
}

func (p *fastJSON) members(field func(key string) bool) bool {
	if !p.eat('{') {
		return false
	}
	if p.eat('}') {
		return true
	}
	for {
		if p.peek() != '"' {
			return false
		}
		key, ok := p.key()
		if !ok || !p.eat(':') {
			return false
		}
		p.space()
		if !field(key) {
			return false
		}
		if p.eat(',') {
			continue
		}
		return p.eat('}')
	}
}

func (p *fastJSON) membersRaw(field func(key []byte) bool) bool {
	if !p.eat('{') {
		return false
	}
	if p.eat('}') {
		return true
	}
	for {
		if p.peek() != '"' {
			return false
		}
		key, ok := p.keyBytes()
		if !ok || !p.eat(':') {
			return false
		}
		p.space()
		if !field(key) {
			return false
		}
		if p.eat(',') {
			continue
		}
		return p.eat('}')
	}
}

func (p *fastJSON) keyBytes() ([]byte, bool) {
	start := p.i + 1
	for j := start; j < len(p.b); j++ {
		c := p.b[j]
		if c == '"' {
			p.i = j + 1
			return p.b[start:j], true
		}
		if c == '\\' || c < 0x20 || c >= 0x80 {
			break
		}
	}
	s, ok := p.str()
	return []byte(s), ok
}

func knownJSONKeyBytes(key []byte, names ...string) (string, bool) {
	for _, name := range names {
		if string(key) == name {
			return name, true
		}
	}
	return knownJSONKey(string(key), names...)
}

func (p *fastJSON) key() (string, bool) {
	start := p.i + 1
	for j := start; j < len(p.b) && j-start <= internMaxLen; j++ {
		c := p.b[j]
		if c == '"' {
			p.i = j + 1
			return internBytes(p.b[start:j]), true
		}
		if c == '\\' || c < 0x20 || c >= 0x80 {
			break
		}
	}
	return p.str()
}

func fastWatermark(b []byte) (*LiveWatermark, bool) {
	p := fastJSON{b: b}
	w, ok := fastWatermarkAt(&p)
	return w, ok && p.done()
}

func fastVector(b []byte) (map[string]json.Number, bool) {
	p := fastJSON{b: b}
	vv, ok := fastVectorAt(&p, nil, "")
	return vv, ok && p.done()
}

func fastWatermarkAt(p *fastJSON) (*LiveWatermark, bool) {
	if p.peek() != '{' {
		return nil, false
	}
	w := &LiveWatermark{}
	var seen [4]bool
	var rawS []byte
	ok := p.membersRaw(func(key []byte) bool {
		name, known := knownJSONKeyBytes(key, "e", "n", "s", "vv")
		if !known {
			return false
		}
		switch name {
		case "e":
			if seen[0] || !isJSONNumberStart(p.peek()) {
				return false
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			seen[0] = true
			w.E = json.Number(internBytes(p.b[start:p.i]))
			return true
		case "s":
			if seen[2] || !isJSONNumberStart(p.peek()) {
				return false
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			seen[2] = true
			rawS = p.b[start:p.i]
			w.S = json.Number(rawS)
			return true
		case "n":
			if seen[1] || p.peek() != '"' {
				return false
			}
			s, ok := p.key()
			if !ok {
				return false
			}
			seen[1], w.N = true, s
			return true
		case "vv":
			if seen[3] || p.peek() != '{' {
				return false
			}
			seen[3] = true
			vv, ok := fastVectorAt(p, rawS, w.S)
			if !ok {
				return false
			}
			w.VV = vv
			return true
		}
		return p.skip(1)
	})
	return w, ok && seen[0] && seen[1] && seen[2] && seen[3]
}

func fastVectorAt(p *fastJSON, hintBytes []byte, hintNum json.Number) (map[string]json.Number, bool) {
	vv := make(map[string]json.Number, 2)
	var keys [8]string
	seen := keys[:0]
	ok := p.members(func(key string) bool {
		for _, k := range seen {
			if k == key {
				return false
			}
		}
		seen = append(seen, key)
		c := p.peek()
		start := p.i
		if !p.skip(1) {
			return false
		}
		if isJSONNumberStart(c) {
			v := p.b[start:p.i]
			if len(hintBytes) > 0 && string(v) == string(hintBytes) {
				vv[key] = hintNum
			} else {
				vv[key] = json.Number(v)
			}
		}
		return true
	})
	return vv, ok
}

type liveFrameQuery struct {
	name string
	raw  []byte
	wire *deltaWire
}

func parseLiveFrame(data []byte, lookup func(string) *liveStore) (liveFrameHead, []liveFrameQuery, bool) {
	var w *LiveWatermark
	var queries []liveFrameQuery
	var cutRaw []byte
	sid := ""
	seenQ, seenC, seenSid := false, false, false
	p := fastJSON{b: data}
	ok := firstJSONByte(data) == '{' && p.membersRaw(func(key []byte) bool {
		name, known := knownJSONKeyBytes(key, "w", "q", "c", "sid")
		switch {
		case !known:
			return false
		case name == "w":
			if w != nil {
				return false
			}
			var ok bool
			w, ok = fastWatermarkAt(&p)
			return ok
		case name == "c":
			start := p.i
			if !p.skip(1) {
				return false
			}
			if !seenC {
				seenC = true
				cutRaw = p.b[start:p.i]
			}
			return true
		case name == "sid":
			start := p.i
			if !p.skip(1) {
				return false
			}
			if !seenSid {
				seenSid = true
				sid, _ = decodeJSONString(p.b[start:p.i])
			}
			return true
		case name == "q":
			if seenQ || p.peek() != '{' {
				return false
			}
			seenQ = true
			queries = make([]liveFrameQuery, 0, 1)
			return p.members(func(query string) bool {
				for i := range queries {
					if queries[i].name == query {
						return false
					}
				}
				start := p.i
				var store *liveStore
				if lookup != nil {
					store = lookup(query)
				}
				d := new(deltaWire)
				if !fastDeltaAt(&p, d, store) {
					p.i = start
					if !p.skip(2) {
						return false
					}
					d = nil
				}
				queries = append(queries, liveFrameQuery{name: query, raw: p.b[start:p.i], wire: d})
				return true
			})
		}
		return p.skip(1)
	}) && p.done()
	if ok && w != nil {
		return liveFrameHead{w: w, cuts: decodeCuts(w, cutRaw), sid: sid}, queries, true
	}
	frame, ok := parseFrame(data)
	if !ok {
		return liveFrameHead{}, nil, false
	}
	sid, _ = decodeJSONString(frame.Sid)
	cuts := decodeCuts(&frame.W, frame.C)
	queries = make([]liveFrameQuery, 0, len(frame.Q))
	for name, raw := range frame.Q {
		queries = append(queries, liveFrameQuery{name: name, raw: raw})
	}
	return liveFrameHead{w: &frame.W, cuts: cuts, sid: sid}, queries, true
}

func fastFieldOp(p *fastJSON) (liveWireFieldOp, bool) {
	var op liveWireFieldOp
	if !p.eat('[') || p.peek() != '"' || p.i+3 > len(p.b) || p.b[p.i+2] != '"' {
		return op, false
	}
	switch p.b[p.i+1] {
	case '=':
		op.Op = liveFieldSet
	case '-':
		op.Op = liveFieldUnset
	default:
		return op, false
	}
	p.i += 3
	if !p.eat(',') {
		return op, false
	}
	path := make([]string, 0, 2)
	if !p.list(func() bool {
		if len(path) >= 64 || p.peek() != '"' {
			return false
		}
		s, ok := p.key()
		path = append(path, s)
		return ok
	}) || len(path) == 0 {
		return op, false
	}
	op.Path = path
	if op.Op == liveFieldSet {
		if !p.eat(',') {
			return op, false
		}
		p.space()
		v, ok := p.value(4)
		if !ok {
			return op, false
		}
		op.Value = v
	}
	return op, p.eat(']')
}

func fastChanges(b []byte) ([]liveWireChange, bool) {
	p := fastJSON{b: b}
	out := make([]liveWireChange, 0, 1)
	ok := p.list(func() bool {
		if !p.eat('[') {
			return false
		}
		id, ok := p.text()
		if !ok || !p.eat(',') {
			return false
		}
		hash, ok := p.text()
		if !ok || !p.eat(',') {
			return false
		}
		ops := make([]liveWireFieldOp, 0, 4)
		if !p.list(func() bool {
			op, ok := fastFieldOp(&p)
			ops = append(ops, op)
			return ok
		}) {
			return false
		}
		out = append(out, liveWireChange{ID: id, Hash: hash, Ops: ops})
		return p.eat(']')
	})
	return out, ok && p.done()
}

func fastRows(b []byte) ([]liveWireRow, bool) {
	p := fastJSON{b: b}
	out := make([]liveWireRow, 0, 1)
	ok := p.list(func() bool {
		var r liveWireRow
		var seen [5]bool
		ok := p.membersRaw(func(key []byte) bool {
			name, known := knownJSONKeyBytes(key, "id", "h", "createdAt", "updatedAt", "data")
			if !known {
				return false
			}
			var slot int
			var target *string
			switch name {
			case "":
				return p.skip(2)
			case "id":
				slot, target = 0, &r.ID
			case "h":
				slot, target = 1, &r.H
			case "createdAt":
				slot, target = 2, &r.CreatedAt
			case "updatedAt":
				slot, target = 3, &r.UpdatedAt
			case "data":
				if seen[4] || p.peek() != '{' {
					return false
				}
				seen[4] = true
				v, ok := p.object(2)
				if ok {
					r.Data = v.(map[string]any)
				}
				return ok
			}
			if seen[slot] {
				return false
			}
			seen[slot] = true
			s, ok := p.text()
			*target = s
			return ok
		})
		if !ok || !seen[0] || !seen[1] || !seen[2] || !seen[3] || !seen[4] || r.ID == "" {
			return false
		}
		out = append(out, r)
		return true
	})
	return out, ok && p.done()
}

func fastIDs(b []byte) ([]string, bool) {
	p := fastJSON{b: b}
	out := make([]string, 0, 1)
	ok := p.list(func() bool {
		s, ok := p.text()
		out = append(out, s)
		return ok
	})
	return out, ok && p.done()
}

func fastDeltaAt(p *fastJSON, d *deltaWire, store *liveStore) bool {
	return p.peek() == '{' && p.membersRaw(func(key []byte) bool {
		name, known := knownJSONKeyBytes(key, "d", "reset", "total", "rm", "put", "chg", "mv", "agg")
		if !known {
			return false
		}
		if name == "agg" && p.peek() == '[' {
			return fastAggregates(p, &d.Agg, store)
		}
		start := p.i
		if !p.skip(1) {
			return false
		}
		var target json.Unmarshaler
		switch name {
		case "":
			return true
		case "d":
			target = &d.D
		case "reset":
			target = &d.Reset
		case "total":
			target = &d.Total
		case "rm":
			target = &d.Rm
		case "put":
			target = &d.Put
		case "chg":
			target = &d.Chg
		case "mv":
			target = &d.Mv
		case "agg":
			target = &d.Agg
		}
		return target.UnmarshalJSON(p.b[start:p.i]) == nil
	})
}

func fastAggregates(p *fastJSON, agg *deltaAggregates, store *liveStore) bool {
	var prev []LiveAggregateRow
	var prevBuf []byte
	var prevSpans [][2]int
	if store != nil {
		store.mu.Lock()
		prev = store.aggregates
		if store.aggRaw {
			prevBuf, prevSpans = store.aggBuf, store.aggSpans
		}
	}
	size := max(len(prev), 4)
	rows := make([]LiveAggregateRow, 0, size)
	spans := make([][2]int, 0, size)
	changed := prev == nil
	allExact := store != nil && len(prevSpans) > 0
	ok := p.list(func() bool {
		start := p.i
		if start >= len(p.b) {
			return false
		}
		if p.b[start] != '{' {
			allExact = false
			_, ok := p.value(1)
			return ok
		}
		i := len(rows)
		var before map[string]any
		if i < len(prev) {
			before = prev[i]
			if i < len(prevSpans) {
				raw := prevBuf[prevSpans[i][0]:prevSpans[i][1]]
				rest := p.b[start:]
				if len(rest) > len(raw) && string(rest[:len(raw)]) == string(raw) && jsonDelimiter(rest[len(raw)]) {
					p.i = start + len(raw)
					rows = append(rows, before)
					spans = append(spans, [2]int{start, p.i})
					return true
				}
			}
		}
		allExact = false
		row, same, ok := p.objectSame(1, before)
		if !ok {
			return false
		}
		if same {
			row = before
		} else {
			changed = true
		}
		rows = append(rows, row)
		spans = append(spans, [2]int{start, p.i})
		return true
	})
	if store != nil {
		store.mu.Unlock()
	}
	if !ok {
		return false
	}
	*agg = deltaAggregates{
		ok:       true,
		fast:     true,
		changed:  changed || len(rows) != len(prev),
		allExact: allExact && len(rows) == len(prevSpans),
		v:        rows,
		src:      p.b,
		spans:    spans,
	}
	return true
}

func jsonDelimiter(c byte) bool {
	switch c {
	case ',', ']', '}', ' ', '\t', '\n', '\r':
		return true
	}
	return false
}

func (s *liveStore) applyAggregatesLocked(agg *deltaAggregates) {
	if !agg.fast {
		s.aggRaw = false
		if next, changed := shareAggregates(s.aggregates, agg.v); changed {
			s.aggregates = next
			s.aggGen++
		}
		return
	}
	if agg.changed {
		s.aggregates = agg.v
		s.aggGen++
	} else if agg.allExact && s.aggRaw {
		return
	}
	buf := s.aggBuf[:0]
	spans := s.aggSpans[:0]
	for _, span := range agg.spans {
		start := len(buf)
		buf = append(buf, agg.src[span[0]:span[1]]...)
		spans = append(spans, [2]int{start, len(buf)})
	}
	if cap(buf) > sseMaxRetained {
		s.aggBuf, s.aggSpans, s.aggRaw = nil, nil, false
		return
	}
	s.aggBuf, s.aggSpans, s.aggRaw = buf, spans, true
}
