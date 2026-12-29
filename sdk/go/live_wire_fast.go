package terrascale

import (
	"strconv"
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

type liveFrameQuery struct {
	name string
	raw  []byte
	wire *deltaWire
}

type singleLiveQuery struct {
	q [1]liveFrameQuery
	d deltaWire
}

func parseLiveFrame(data []byte, lookup func(string) *liveStore) (liveFrameHead, []liveFrameQuery, bool) {
	var w *LiveWatermark
	var single *singleLiveQuery
	var queries []liveFrameQuery
	var cutRaw []byte
	sid := ""
	seenQ, seenC, seenSid := false, false, false
	p := fastJSON{b: data}
	ok := firstJSONByte(data) == '{' && p.membersRaw(func(key []byte) bool {
		switch string(key) {
		case "w":
			if w != nil {
				return false
			}
			var ok bool
			w, ok = fastWatermarkAt(&p)
			return ok
		case "c":
			start := p.i
			if !p.skip(1) {
				return false
			}
			if !seenC {
				seenC = true
				cutRaw = p.b[start:p.i]
			}
			return true
		case "sid":
			start := p.i
			if !p.skip(1) {
				return false
			}
			if !seenSid {
				seenSid = true
				sid, _ = decodeJSONString(p.b[start:p.i])
			}
			return true
		case "q":
			if seenQ || p.peek() != '{' {
				return false
			}
			seenQ = true
			return p.membersRaw(func(qkey []byte) bool {
				query := internBytes(qkey)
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
				var d *deltaWire
				if single == nil {
					single = new(singleLiveQuery)
					d = &single.d
				} else {
					d = new(deltaWire)
				}
				if !fastDeltaAt(&p, d, store) {
					p.i = start
					if !p.skip(2) {
						return false
					}
					d = nil
				}
				entry := liveFrameQuery{name: query, raw: p.b[start:p.i], wire: d}
				if len(queries) == 0 && single != nil {
					single.q[0] = entry
					queries = single.q[:1]
				} else {
					queries = append(queries, entry)
				}
				return true
			})
		}
		if _, known := knownJSONKeyBytes(key, "w", "q", "c", "sid"); !known {
			return false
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

func fastFieldOp(p *fastJSON, arena *[]string) (liveWireFieldOp, bool) {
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
	var path []string
	var startIdx int
	inArena := arena != nil
	if inArena {
		startIdx = len(*arena)
	}
	if !p.list(func() bool {
		if inArena && len(*arena)-startIdx >= 64 || !inArena && len(path) >= 64 {
			return false
		}
		c := p.peek()
		var seg string
		if c == '"' {
			s, ok := p.key()
			if !ok {
				return false
			}
			seg = s
		} else if c >= '0' && c <= '9' {
			start := p.i
			if !p.skip(1) {
				return false
			}
			idx, ok := parseNonNegIntBytes(p.b[start:p.i])
			if !ok {
				return false
			}
			seg = strconv.Itoa(idx)
		} else {
			return false
		}
		if inArena {
			if len(*arena) < cap(*arena) {
				*arena = append(*arena, seg)
			} else {
				path = make([]string, len(*arena)-startIdx, len(*arena)-startIdx+4)
				copy(path, (*arena)[startIdx:])
				path = append(path, seg)
				inArena = false
			}
		} else {
			path = append(path, seg)
		}
		return true
	}) {
		return op, false
	}
	if inArena {
		n := len(*arena)
		if n == startIdx {
			return op, false
		}
		path = (*arena)[startIdx:n:n]
	} else if len(path) == 0 {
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
	out, ok := fastChangesAt(&p)
	return out, ok && p.done()
}

type singleChange struct {
	c     [1]liveWireChange
	ops   [4]liveWireFieldOp
	paths [8]string
}

func fastChangesAt(p *fastJSON) ([]liveWireChange, bool) {
	var sc *singleChange
	var out []liveWireChange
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
		var ops []liveWireFieldOp
		var arena []string
		if sc == nil {
			sc = new(singleChange)
			ops = sc.ops[:0]
			arena = sc.paths[:0]
		} else {
			ops = make([]liveWireFieldOp, 0, 4)
			arena = make([]string, 0, 8)
		}
		if !p.list(func() bool {
			op, ok := fastFieldOp(p, &arena)
			ops = append(ops, op)
			return ok
		}) {
			return false
		}
		entry := liveWireChange{ID: id, Hash: hash, Ops: ops}
		if len(out) == 0 {
			sc.c[0] = entry
			out = sc.c[:1]
		} else {
			out = append(out, entry)
		}
		return p.eat(']')
	})
	return out, ok
}

func fastRows(b []byte) ([]liveWireRow, bool) {
	p := fastJSON{b: b}
	out, ok := fastRowsAt(&p)
	return out, ok && p.done()
}

func fastRowsAt(p *fastJSON) ([]liveWireRow, bool) {
	out := make([]liveWireRow, 0, 1)
	ok := p.list(func() bool {
		var r liveWireRow
		var seen [5]bool
		ok := p.membersRaw(func(key []byte) bool {
			var slot int
			var target *string
			switch string(key) {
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
			default:
				if _, known := knownJSONKeyBytes(key, "id", "h", "createdAt", "updatedAt", "data"); !known {
					return false
				}
				return p.skip(2)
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
	return out, ok
}

func fastIDs(b []byte) ([]string, bool) {
	p := fastJSON{b: b}
	out, ok := fastIDsAt(&p)
	return out, ok && p.done()
}

func fastIDsAt(p *fastJSON) ([]string, bool) {
	out := make([]string, 0, 1)
	ok := p.list(func() bool {
		s, ok := p.text()
		out = append(out, s)
		return ok
	})
	return out, ok
}

func fastMovesAt(p *fastJSON) ([]liveWireMove, bool) {
	out := make([]liveWireMove, 0, 1)
	ok := p.list(func() bool {
		if !p.eat('[') {
			return false
		}
		id, ok := p.text()
		if !ok || !p.eat(',') {
			return false
		}
		c := p.peek()
		var mv liveWireMove
		mv.ID = id
		if c == 'n' {
			if _, ok := p.literal("null", nil); !ok {
				return false
			}
		} else if c == '"' {
			after, ok := p.str()
			if !ok {
				return false
			}
			mv.AfterID = &after
		} else {
			return false
		}
		out = append(out, mv)
		return p.eat(']')
	})
	return out, ok
}

func fastDeltaAt(p *fastJSON, d *deltaWire, store *liveStore) bool {
	return p.peek() == '{' && p.membersRaw(func(key []byte) bool {
		switch string(key) {
		case "d":
			if p.peek() == '"' {
				s, ok := p.str()
				if !ok {
					return false
				}
				d.D = deltaText(s)
				return true
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			return d.D.UnmarshalJSON(p.b[start:p.i]) == nil
		case "reset":
			if p.peek() == 't' {
				if _, ok := p.literal("true", nil); ok {
					d.Reset = true
					return true
				}
				return false
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			return d.Reset.UnmarshalJSON(p.b[start:p.i]) == nil
		case "total":
			start := p.i
			if !p.skip(1) {
				return false
			}
			return d.Total.UnmarshalJSON(p.b[start:p.i]) == nil
		case "rm":
			d.Rm.present = true
			if p.peek() == '[' {
				start := p.i
				if ids, ok := fastIDsAt(p); ok {
					d.Rm.v, d.Rm.ok = ids, true
					return true
				}
				p.i = start
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			return d.Rm.UnmarshalJSON(p.b[start:p.i]) == nil
		case "put":
			d.Put.present = true
			if p.peek() == '[' {
				start := p.i
				if rows, ok := fastRowsAt(p); ok {
					d.Put.v, d.Put.ok = rows, true
					return true
				}
				p.i = start
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			return d.Put.UnmarshalJSON(p.b[start:p.i]) == nil
		case "chg":
			d.Chg.present = true
			if p.peek() == '[' {
				start := p.i
				if changes, ok := fastChangesAt(p); ok {
					d.Chg.v, d.Chg.ok = changes, true
					return true
				}
				p.i = start
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			return d.Chg.UnmarshalJSON(p.b[start:p.i]) == nil
		case "mv":
			d.Mv.present = true
			if p.peek() == '[' {
				start := p.i
				if moves, ok := fastMovesAt(p); ok {
					d.Mv.v, d.Mv.ok = moves, true
					return true
				}
				p.i = start
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			return d.Mv.UnmarshalJSON(p.b[start:p.i]) == nil
		case "agg":
			if p.peek() == '[' {
				return fastAggregates(p, &d.Agg, store)
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			return d.Agg.UnmarshalJSON(p.b[start:p.i]) == nil
		}
		if _, known := knownJSONKeyBytes(key, "d", "reset", "total", "rm", "put", "chg", "mv", "agg"); !known {
			return false
		}
		return p.skip(1)
	})
}
