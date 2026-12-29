package terrascale

import (
	"math"
	"strconv"
	"strings"
	"unicode/utf16"
	"unicode/utf8"
)

const fastJSONMaxDepth = 512

type fastJSON struct {
	b          []byte
	i          int
	strTab     *[32]string
	strScratch []string
}

func decodeJSONAny(b []byte) (any, bool) {
	p := fastJSON{b: b}
	p.space()
	v, ok := p.value(0)
	if !ok {
		return nil, false
	}
	p.space()
	return v, p.i == len(p.b)
}

func decodeJSONArray(b []byte) ([]any, bool) {
	if v, ok := decodeJSONAny(b); ok {
		items, isArray := v.([]any)
		return items, isArray
	}
	var items []any
	if unmarshalExact(b, &items) != nil {
		return nil, false
	}
	return items, true
}

func (p *fastJSON) space() {
	if p.i < len(p.b) && p.b[p.i] > ' ' {
		return
	}
	for p.i < len(p.b) {
		switch p.b[p.i] {
		case ' ', '\t', '\n', '\r':
			p.i++
		default:
			return
		}
	}
}

func (p *fastJSON) literal(word string, v any) (any, bool) {
	if len(p.b)-p.i < len(word) || string(p.b[p.i:p.i+len(word)]) != word {
		return nil, false
	}
	p.i += len(word)
	return v, true
}

func (p *fastJSON) value(depth int) (any, bool) {
	if p.i >= len(p.b) || depth > fastJSONMaxDepth {
		return nil, false
	}
	switch c := p.b[p.i]; {
	case c == '{':
		return p.object(depth)
	case c == '[':
		return p.array(depth)
	case c == '"':
		s, ok := p.str()
		return s, ok
	case c == 't':
		return p.literal("true", true)
	case c == 'f':
		return p.literal("false", false)
	case c == 'n':
		return p.literal("null", nil)
	case c == '-' || (c >= '0' && c <= '9'):
		return p.number()
	}
	return nil, false
}

func (p *fastJSON) object(depth int) (any, bool) {
	out, _, ok := p.objectSame(depth, nil)
	if !ok {
		return nil, false
	}
	return out, true
}

func (p *fastJSON) objectSame(depth int, prev map[string]any) (map[string]any, bool, bool) {
	p.i++
	size := 8
	if len(prev) > size {
		size = len(prev)
	}
	out := make(map[string]any, size)
	same := prev != nil
	p.space()
	if p.i < len(p.b) && p.b[p.i] == '}' {
		p.i++
		return out, same && len(prev) == 0, true
	}
	for {
		p.space()
		if p.i >= len(p.b) || p.b[p.i] != '"' {
			return nil, false, false
		}
		key, ok := p.key()
		if !ok {
			return nil, false, false
		}
		p.space()
		if p.i >= len(p.b) || p.b[p.i] != ':' {
			return nil, false, false
		}
		p.i++
		p.space()
		var hint any
		found := false
		if prev != nil && p.i < len(p.b) && (same || p.b[p.i] == '"') {
			hint, found = prev[key]
		}
		v, reused, ok := p.valueLike(depth+1, hint)
		if !ok {
			return nil, false, false
		}
		n := len(out)
		out[key] = v
		if len(out) == n {
			return nil, false, false
		}
		if same {
			same = found && (reused || sameValue(hint, v))
		}
		p.space()
		if p.i >= len(p.b) {
			return nil, false, false
		}
		switch p.b[p.i] {
		case ',':
			p.i++
		case '}':
			p.i++
			return out, same && len(out) == len(prev), true
		default:
			return nil, false, false
		}
	}
}

func (p *fastJSON) array(depth int) (any, bool) {
	p.i++
	out := make([]any, 0, 4)
	p.space()
	if p.i < len(p.b) && p.b[p.i] == ']' {
		p.i++
		return out, true
	}
	for {
		p.space()
		v, ok := p.value(depth + 1)
		if !ok {
			return nil, false
		}
		out = append(out, v)
		p.space()
		if p.i >= len(p.b) {
			return nil, false
		}
		switch p.b[p.i] {
		case ',':
			p.i++
		case ']':
			p.i++
			return out, true
		default:
			return nil, false
		}
	}
}

func (p *fastJSON) str() (string, bool) {
	start := p.i + 1
	ascii := true
	b := p.b
	for j := start; j < len(b); j++ {
		c := b[j]
		switch {
		case c == '"':
			p.i = j + 1
			raw := b[start:j]
			if !ascii && !utf8.Valid(raw) {
				return "", false
			}
			if p.strTab != nil && len(raw) <= 32 {
				n := len(raw)
				if n == 0 {
					return "", true
				}
				h := uint32(raw[0]) + uint32(raw[n-1])*31 + uint32(n)*17 + uint32(raw[n>>1])*131
				slot := &p.strTab[h&31]
				if *slot == string(raw) {
					return *slot, true
				}
				s := string(raw)
				*slot = s
				return s, true
			}
			return string(raw), true
		case c == '\\':
			return p.escaped(start, j)
		case c < 0x20:
			return "", false
		case c >= 0x80:
			ascii = false
		}
	}
	return "", false
}

func (p *fastJSON) escaped(start, first int) (string, bool) {
	out := make([]byte, 0, first-start+32)
	out = append(out, p.b[start:first]...)
	j := first
	for j < len(p.b) {
		c := p.b[j]
		switch {
		case c == '"':
			if !utf8.Valid(out) {
				return "", false
			}
			p.i = j + 1
			return string(out), true
		case c < 0x20:
			return "", false
		case c != '\\':
			out = append(out, c)
			j++
			continue
		}
		if j+1 >= len(p.b) {
			return "", false
		}
		switch e := p.b[j+1]; e {
		case '"', '\\', '/':
			out = append(out, e)
		case 'b':
			out = append(out, '\b')
		case 'f':
			out = append(out, '\f')
		case 'n':
			out = append(out, '\n')
		case 'r':
			out = append(out, '\r')
		case 't':
			out = append(out, '\t')
		case 'u':
			r, n, ok := p.unicode(j)
			if !ok {
				return "", false
			}
			out = utf8.AppendRune(out, r)
			j += n
			continue
		default:
			return "", false
		}
		j += 2
	}
	return "", false
}

func (p *fastJSON) hex4(at int) (rune, bool) {
	if at+4 > len(p.b) {
		return 0, false
	}
	var r rune
	for _, c := range p.b[at : at+4] {
		switch {
		case c >= '0' && c <= '9':
			r = r<<4 | rune(c-'0')
		case c >= 'a' && c <= 'f':
			r = r<<4 | rune(c-'a'+10)
		case c >= 'A' && c <= 'F':
			r = r<<4 | rune(c-'A'+10)
		default:
			return 0, false
		}
	}
	return r, true
}

func (p *fastJSON) unicode(j int) (rune, int, bool) {
	r, ok := p.hex4(j + 2)
	if !ok {
		return 0, 0, false
	}
	if !utf16.IsSurrogate(r) {
		return r, 6, true
	}
	if r >= 0xDC00 || j+12 > len(p.b) || p.b[j+6] != '\\' || p.b[j+7] != 'u' {
		return 0, 0, false
	}
	lo, ok := p.hex4(j + 8)
	if !ok {
		return 0, 0, false
	}
	combined := utf16.DecodeRune(r, lo)
	if combined == utf8.RuneError {
		return 0, 0, false
	}
	return combined, 12, true
}

var fastSmallFloats = func() (out [1024]any) {
	for i := range out {
		out[i] = float64(i)
	}
	return out
}()

func (p *fastJSON) scanNumber() (int, bool, bool) {
	j := p.i
	if j >= len(p.b) {
		return 0, false, false
	}
	if p.b[j] == '-' {
		j++
	}
	if j >= len(p.b) {
		return 0, false, false
	}
	if p.b[j] == '0' {
		j++
	} else if p.b[j] >= '1' && p.b[j] <= '9' {
		for j < len(p.b) && p.b[j] >= '0' && p.b[j] <= '9' {
			j++
		}
	} else {
		return 0, false, false
	}
	integer := true
	if j < len(p.b) && p.b[j] == '.' {
		integer = false
		j++
		digits := j
		for j < len(p.b) && p.b[j] >= '0' && p.b[j] <= '9' {
			j++
		}
		if j == digits {
			return 0, false, false
		}
	}
	if j < len(p.b) && (p.b[j] == 'e' || p.b[j] == 'E') {
		integer = false
		j++
		if j < len(p.b) && (p.b[j] == '+' || p.b[j] == '-') {
			j++
		}
		digits := j
		for j < len(p.b) && p.b[j] >= '0' && p.b[j] <= '9' {
			j++
		}
		if j == digits {
			return 0, false, false
		}
	}
	return j, integer, true
}

func (p *fastJSON) float() (float64, bool) {
	start := p.i
	end, integer, ok := p.scanNumber()
	if !ok {
		return 0, false
	}
	p.i = end
	text := p.b[start:end]
	if integer && len(text) <= 15 && text[0] != '-' {
		var n int64
		for _, c := range text {
			n = n*10 + int64(c-'0')
		}
		return float64(n), true
	}
	if integer && len(text) <= 16 && len(text) > 1 && text[0] == '-' && string(text) != "-0" {
		var n int64
		for _, c := range text[1:] {
			n = n*10 + int64(c-'0')
		}
		return float64(-n), true
	}
	f, err := strconv.ParseFloat(string(text), 64)
	if err != nil {
		return 0, false
	}
	return f, true
}

func boxFloat(f float64) any {
	if f >= 0 && f < float64(len(fastSmallFloats)) {
		if n := int(f); float64(n) == f && (n != 0 || !math.Signbit(f)) {
			return fastSmallFloats[n]
		}
	}
	return f
}

func (p *fastJSON) number() (any, bool) {
	start := p.i
	f, ok := p.float()
	if !ok {
		return nil, false
	}
	return boxNumber(p.b[start:p.i], f), true
}

func (p *fastJSON) valueLike(depth int, hint any) (any, bool, bool) {
	if p.i < len(p.b) {
		switch c := p.b[p.i]; {
		case c == '"':
			if h, isString := hint.(string); isString {
				start := p.i + 1
				for j := start; j < len(p.b) && j-start <= len(h); j++ {
					c := p.b[j]
					if c == '"' {
						if string(p.b[start:j]) == h {
							p.i = j + 1
							return hint, true, true
						}
						break
					}
					if c == '\\' || c < 0x20 || c >= 0x80 {
						break
					}
				}
			}
		case c == '-' || (c >= '0' && c <= '9'):
			if h, isFloat := hint.(float64); isFloat {
				start := p.i
				f, ok := p.float()
				if !ok {
					return nil, false, false
				}
				v := boxNumber(p.b[start:p.i], f)
				if _, exact := v.(float64); exact && f == h && (f != 0 || math.Signbit(f) == math.Signbit(h)) {
					return hint, true, true
				}
				return v, false, true
			}
		}
	}
	v, ok := p.value(depth)
	return v, false, ok
}

func (p *fastJSON) skip(depth int) bool {
	if p.i >= len(p.b) || depth > fastJSONMaxDepth {
		return false
	}
	switch c := p.b[p.i]; {
	case c == '{':
		return p.skipObject(depth)
	case c == '[':
		return p.skipArray(depth)
	case c == '"':
		return p.skipString()
	case c == 't':
		_, ok := p.literal("true", nil)
		return ok
	case c == 'f':
		_, ok := p.literal("false", nil)
		return ok
	case c == 'n':
		_, ok := p.literal("null", nil)
		return ok
	case c == '-' || (c >= '0' && c <= '9'):
		end, _, ok := p.scanNumber()
		p.i = end
		return ok
	}
	return false
}

func (p *fastJSON) skipString() bool {
	for j := p.i + 1; j < len(p.b); j++ {
		c := p.b[j]
		switch {
		case c == '"':
			p.i = j + 1
			return true
		case c == '\\' || c < 0x20 || c >= 0x80:
			_, ok := p.str()
			return ok
		}
	}
	return false
}

func (p *fastJSON) skipObject(depth int) bool {
	p.i++
	p.space()
	if p.i < len(p.b) && p.b[p.i] == '}' {
		p.i++
		return true
	}
	for {
		p.space()
		if p.i >= len(p.b) || p.b[p.i] != '"' || !p.skipString() {
			return false
		}
		p.space()
		if p.i >= len(p.b) || p.b[p.i] != ':' {
			return false
		}
		p.i++
		p.space()
		if !p.skip(depth + 1) {
			return false
		}
		p.space()
		if p.i >= len(p.b) {
			return false
		}
		switch p.b[p.i] {
		case ',':
			p.i++
		case '}':
			p.i++
			return true
		default:
			return false
		}
	}
}

func (p *fastJSON) skipArray(depth int) bool {
	p.i++
	p.space()
	if p.i < len(p.b) && p.b[p.i] == ']' {
		p.i++
		return true
	}
	for {
		p.space()
		if !p.skip(depth + 1) {
			return false
		}
		p.space()
		if p.i >= len(p.b) {
			return false
		}
		switch p.b[p.i] {
		case ',':
			p.i++
		case ']':
			p.i++
			return true
		default:
			return false
		}
	}
}

func scanJSONObject(b []byte, field func(key string, raw []byte) bool) bool {
	p := fastJSON{b: b}
	p.space()
	if p.i >= len(p.b) || p.b[p.i] != '{' {
		return false
	}
	p.i++
	p.space()
	if p.i < len(p.b) && p.b[p.i] == '}' {
		p.i++
		p.space()
		return p.i == len(p.b)
	}
	for {
		p.space()
		if p.i >= len(p.b) || p.b[p.i] != '"' {
			return false
		}
		key, ok := p.str()
		if !ok {
			return false
		}
		p.space()
		if p.i >= len(p.b) || p.b[p.i] != ':' {
			return false
		}
		p.i++
		p.space()
		start := p.i
		if !p.skip(1) || !field(key, p.b[start:p.i]) {
			return false
		}
		p.space()
		if p.i >= len(p.b) {
			return false
		}
		switch p.b[p.i] {
		case ',':
			p.i++
		case '}':
			p.i++
			p.space()
			return p.i == len(p.b)
		default:
			return false
		}
	}
}

var jsonKeyStripper = strings.NewReplacer("_", "", "-", "")

func knownJSONKey(key string, names ...string) (string, bool) {
	for _, name := range names {
		if key == name {
			return name, true
		}
	}
	loose := jsonKeyStripper.Replace(key)
	for _, name := range names {
		if strings.EqualFold(key, name) || strings.EqualFold(loose, name) {
			return "", false
		}
	}
	return "", true
}
