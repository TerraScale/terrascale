package terrascale

import (
	"encoding/json"
	"math"
)

var liveRootFields = [...]string{"data", "createdAt", "updatedAt"}

func isLiveRootField(s string) bool {
	for _, f := range liveRootFields {
		if f == s {
			return true
		}
	}
	return false
}

func copyRecord(src map[string]any, skip string) map[string]any {
	out := make(map[string]any, len(src))
	for k, v := range src {
		if k != skip {
			out[k] = v
		}
	}
	return out
}

func withKey(src map[string]any, key string, value any) map[string]any {
	out := make(map[string]any, len(src)+1)
	for k, v := range src {
		out[k] = v
	}
	out[key] = value
	return out
}

func nestValue(path []string, value any) any {
	v := value
	for i := len(path) - 1; i >= 0; i-- {
		v = map[string]any{path[i]: v}
	}
	return v
}

func scalarIs(a, b any) bool {
	switch x := a.(type) {
	case nil:
		return b == nil
	case string:
		y, ok := b.(string)
		return ok && x == y
	case bool:
		y, ok := b.(bool)
		return ok && x == y
	case float64:
		y, ok := b.(float64)
		return ok && floatIs(x, y)
	case json.Number:
		y, ok := b.(json.Number)
		return ok && x == y
	}
	return false
}

func floatIs(x, y float64) bool {
	if x == y {
		return x != 0 || math.Signbit(x) == math.Signbit(y)
	}
	return x != x && y != y
}

func parseNonNegIntBytes(b []byte) (int, bool) {
	if len(b) == 0 {
		return 0, false
	}
	var n int64
	for _, c := range b {
		if c < '0' || c > '9' {
			return 0, false
		}
		n = n*10 + int64(c-'0')
		if n > math.MaxInt32 {
			return 0, false
		}
	}
	return int(n), true
}

func deleteSliceAt(src []any, idx int) []any {
	out := make([]any, len(src)-1)
	copy(out, src[:idx])
	copy(out[idx:], src[idx+1:])
	return out
}

func replaceSliceAt(src []any, idx int, value any) []any {
	out := make([]any, len(src))
	copy(out, src)
	out[idx] = value
	return out
}

func appendSliceCopy(src []any, value any) []any {
	out := make([]any, len(src)+1)
	copy(out, src)
	out[len(src)] = value
	return out
}

func applyAt(container any, path []string, index int, op *liveWireFieldOp) (any, bool, bool) {
	switch c := container.(type) {
	case map[string]any:
		return applyAtMap(c, path, index, op)
	case []any:
		return applyAtSlice(c, path, index, op)
	}
	return nil, false, false
}

func applyAtMap(m map[string]any, path []string, index int, op *liveWireFieldOp) (any, bool, bool) {
	key := path[index]
	current, present := m[key]
	if index == len(path)-1 {
		if op.Op == liveFieldUnset {
			if !present {
				return m, false, true
			}
			return copyRecord(m, key), true, true
		}
		if present && scalarIs(current, op.Value) {
			return m, false, true
		}
		return withKey(m, key, op.Value), true, true
	}
	if !present {
		if op.Op == liveFieldUnset {
			return m, false, true
		}
		return withKey(m, key, nestValue(path[index+1:], op.Value)), true, true
	}
	next, changed, ok := applyAt(current, path, index+1, op)
	if !ok {
		return nil, false, false
	}
	if !changed {
		return m, false, true
	}
	return withKey(m, key, next), true, true
}

func applyAtSlice(arr []any, path []string, index int, op *liveWireFieldOp) (any, bool, bool) {
	idx, ok := parseNonNegIntBytes([]byte(path[index]))
	if !ok {
		return nil, false, false
	}
	if index == len(path)-1 {
		if op.Op == liveFieldUnset {
			if idx >= len(arr) {
				return arr, false, true
			}
			return deleteSliceAt(arr, idx), true, true
		}
		if idx < len(arr) {
			if scalarIs(arr[idx], op.Value) {
				return arr, false, true
			}
			return replaceSliceAt(arr, idx, op.Value), true, true
		}
		if idx == len(arr) {
			return appendSliceCopy(arr, op.Value), true, true
		}
		return nil, false, false
	}
	if idx >= len(arr) {
		if op.Op == liveFieldUnset {
			return arr, false, true
		}
		return nil, false, false
	}
	next, changed, ok := applyAt(arr[idx], path, index+1, op)
	if !ok {
		return nil, false, false
	}
	if !changed {
		return arr, false, true
	}
	return replaceSliceAt(arr, idx, next), true, true
}

func applyFieldOps(row *LiveRow, ops []liveWireFieldOp) (*LiveRow, bool) {
	if row == nil {
		return nil, false
	}
	current := row
	copied := false
	dataCopied := false
	for i := range ops {
		op := &ops[i]
		if (op.Op != liveFieldSet && op.Op != liveFieldUnset) || len(op.Path) == 0 {
			return nil, false
		}
		root := op.Path[0]
		if root == "data" {
			if len(op.Path) == 1 {
				data, ok := op.Value.(map[string]any)
				if op.Op == liveFieldUnset || !ok {
					return nil, false
				}
				if !copied {
					clone := *current
					current = &clone
					copied = true
				}
				current.Data = data
				dataCopied = false
				continue
			}
			if len(op.Path) == 2 {
				key := op.Path[1]
				if op.Op == liveFieldUnset {
					if _, present := current.Data[key]; !present {
						continue
					}
					if !dataCopied {
						if !copied {
							clone := *current
							current = &clone
							copied = true
						}
						current.Data = copyRecord(current.Data, key)
						dataCopied = true
					} else {
						delete(current.Data, key)
					}
					continue
				}
				if prev, present := current.Data[key]; present && scalarIs(prev, op.Value) {
					continue
				}
				if !dataCopied {
					if !copied {
						clone := *current
						current = &clone
						copied = true
					}
					current.Data = withKey(current.Data, key, op.Value)
					dataCopied = true
				} else {
					current.Data[key] = op.Value
				}
				continue
			}
			next, changed, ok := applyAt(map[string]any(current.Data), op.Path, 1, op)
			if !ok {
				return nil, false
			}
			if changed {
				if !copied {
					clone := *current
					current = &clone
					copied = true
				}
				current.Data = next.(map[string]any)
				dataCopied = true
			}
			continue
		}
		if root != "createdAt" && root != "updatedAt" {
			return nil, false
		}
		if len(op.Path) != 1 {
			return nil, false
		}
		value := ""
		if op.Op == liveFieldSet {
			s, ok := op.Value.(string)
			if !ok {
				return nil, false
			}
			value = s
		}
		if root == "updatedAt" {
			if current.UpdatedAt != value {
				if !copied {
					clone := *current
					current = &clone
					copied = true
				}
				current.UpdatedAt = value
			}
		} else {
			if current.CreatedAt != value {
				if !copied {
					clone := *current
					current = &clone
					copied = true
				}
				current.CreatedAt = value
			}
		}
	}
	return current, true
}

func skipJSONWS(b []byte, i int) int {
	for i < len(b) {
		switch b[i] {
		case ' ', '\t', '\n', '\r':
			i++
		default:
			return i
		}
	}
	return i
}

var plainASCIIChar = func() (t [256]bool) {
	for c := 0x20; c < 0x80; c++ {
		if c != '"' && c != '\\' {
			t[c] = true
		}
	}
	return t
}()

func skipPlainASCIIString(b []byte, i int) (int, bool) {
	n := len(b)
	for i < n && plainASCIIChar[b[i]] {
		i++
	}
	if i < n && b[i] == '"' {
		return i + 1, true
	}
	return 0, false
}

func skipAggObject(b []byte, objStart int) (int, bool) {
	n := len(b)
	i := objStart + 1
	if i >= n {
		return 0, false
	}
	if b[i] != '"' {
		if b[i] <= ' ' {
			i = skipJSONWS(b, i)
		}
		if i < n && b[i] == '}' {
			return i + 1, true
		}
		if i >= n || b[i] != '"' {
			return 0, false
		}
	}
	for {
		i++
		for i < n && plainASCIIChar[b[i]] {
			i++
		}
		if i >= n || b[i] != '"' {
			p := fastJSON{b: b, i: objStart}
			if !p.skipObject(1) {
				return 0, false
			}
			return p.i, true
		}
		i++
		if i >= n {
			return 0, false
		}
		if b[i] != ':' {
			if b[i] <= ' ' {
				i = skipJSONWS(b, i)
			}
			if i >= n || b[i] != ':' {
				return 0, false
			}
		}
		i++
		if i >= n {
			return 0, false
		}
		c := b[i]
		if c == '"' {
			i++
			for i < n && plainASCIIChar[b[i]] {
				i++
			}
			if i >= n || b[i] != '"' {
				p := fastJSON{b: b, i: objStart}
				if !p.skipObject(1) {
					return 0, false
				}
				return p.i, true
			}
			i++
		} else if c >= '1' && c <= '9' {
			i++
			for i < n && b[i] >= '0' && b[i] <= '9' {
				i++
			}
			if i < n && (b[i] == '.' || b[i] == 'e' || b[i] == 'E') {
				p := fastJSON{b: b, i: objStart}
				if !p.skipObject(1) {
					return 0, false
				}
				return p.i, true
			}
		} else if c == '0' {
			i++
			if i < n && ((b[i] >= '0' && b[i] <= '9') || b[i] == '.' || b[i] == 'e' || b[i] == 'E') {
				p := fastJSON{b: b, i: objStart}
				if !p.skipObject(1) {
					return 0, false
				}
				return p.i, true
			}
		} else {
			p := fastJSON{b: b, i: objStart}
			if !p.skipObject(1) {
				return 0, false
			}
			return p.i, true
		}
		if i >= n {
			return 0, false
		}
		if b[i] == ',' {
			i++
			if i < n && b[i] == '"' {
				continue
			}
			if i < n && b[i] <= ' ' {
				i = skipJSONWS(b, i)
			}
			if i < n && b[i] == '"' {
				continue
			}
			return 0, false
		}
		if b[i] == '}' {
			return i + 1, true
		}
		if b[i] <= ' ' {
			i = skipJSONWS(b, i)
			if i < n && b[i] == ',' {
				i++
				if i < n && b[i] <= ' ' {
					i = skipJSONWS(b, i)
				}
				if i < n && b[i] == '"' {
					continue
				}
				return 0, false
			}
			if i < n && b[i] == '}' {
				return i + 1, true
			}
		}
		return 0, false
	}
}

func fastSkipAggArray(b []byte, start int) (int, bool) {
	n := len(b)
	i := start
	if i >= n || b[i] != '[' {
		return 0, false
	}
	i++
	if i < n && b[i] <= ' ' {
		i = skipJSONWS(b, i)
	}
	if i < n && b[i] == ']' {
		return i + 1, true
	}
	for {
		if i < n && b[i] <= ' ' {
			i = skipJSONWS(b, i)
		}
		if i >= n {
			return 0, false
		}
		if b[i] == '{' {
			var ok bool
			if i, ok = skipAggObject(b, i); !ok {
				return 0, false
			}
		} else {
			p := fastJSON{b: b, i: i}
			if !p.skip(1) {
				return 0, false
			}
			i = p.i
		}
		if i < n && b[i] <= ' ' {
			i = skipJSONWS(b, i)
		}
		if i >= n {
			return 0, false
		}
		if b[i] == ',' {
			i++
			continue
		}
		if b[i] == ']' {
			return i + 1, true
		}
		return 0, false
	}
}

func fastWatermark(b []byte) (*LiveWatermark, bool) {
	p := fastJSON{b: b}
	w, ok := fastWatermarkAt(&p)
	return w, ok && p.done()
}

func fastVector(b []byte) (map[string]json.Number, bool) {
	p := fastJSON{b: b}
	vv, ok := fastVectorAt(&p, nil, "", "")
	return vv, ok && p.done()
}

func fastScanUInt(p *fastJSON) ([]byte, bool) {
	start := p.i
	b := p.b
	if start >= len(b) {
		return nil, false
	}
	c := b[start]
	if c >= '1' && c <= '9' {
		j := start + 1
		for j < len(b) && b[j] >= '0' && b[j] <= '9' {
			j++
		}
		if j < len(b) && (b[j] == '.' || b[j] == 'e' || b[j] == 'E') {
			return nil, false
		}
		p.i = j
		return b[start:j], true
	}
	if c == '0' && (start+1 >= len(b) || (b[start+1] != '.' && b[start+1] != 'e' && b[start+1] != 'E' && (b[start+1] < '0' || b[start+1] > '9'))) {
		p.i = start + 1
		return b[start : start+1], true
	}
	return nil, false
}

func fastWatermarkAt(p *fastJSON) (*LiveWatermark, bool) {
	if p.peek() != '{' {
		return nil, false
	}
	w := &LiveWatermark{}
	var seen [4]bool
	var rawS []byte
	ok := p.membersRaw(func(key []byte) bool {
		switch string(key) {
		case "e":
			if seen[0] {
				return false
			}
			if raw, ok := fastScanUInt(p); ok {
				seen[0] = true
				w.E = json.Number(internBytes(raw))
				return true
			}
			if !isJSONNumberStart(p.peek()) {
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
			if seen[2] {
				return false
			}
			if raw, ok := fastScanUInt(p); ok {
				seen[2], rawS, w.S = true, raw, json.Number(raw)
				return true
			}
			if !isJSONNumberStart(p.peek()) {
				return false
			}
			start := p.i
			if !p.skip(1) {
				return false
			}
			seen[2], rawS = true, p.b[start:p.i]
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
			vv, ok := fastVectorAt(p, rawS, w.S, w.N)
			if !ok {
				return false
			}
			w.VV = vv
			return true
		}
		if _, known := knownJSONKeyBytes(key, "e", "n", "s", "vv"); !known {
			return false
		}
		return p.skip(1)
	})
	return w, ok && seen[0] && seen[1] && seen[2] && seen[3]
}

func fastVectorAt(p *fastJSON, hintBytes []byte, hintNum json.Number, hintKey string) (map[string]json.Number, bool) {
	vv := make(map[string]json.Number, 2)
	var keys [8]string
	seen := keys[:0]
	ok := p.membersRaw(func(k []byte) bool {
		var key string
		if hintKey != "" && string(k) == hintKey {
			key = hintKey
		} else {
			key = internBytes(k)
		}
		for _, prev := range seen {
			if prev == key {
				return false
			}
		}
		seen = append(seen, key)
		if raw, ok := fastScanUInt(p); ok {
			if len(hintBytes) > 0 && string(raw) == string(hintBytes) {
				vv[key] = hintNum
			} else {
				vv[key] = json.Number(raw)
			}
			return true
		}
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
