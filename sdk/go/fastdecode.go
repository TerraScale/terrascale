package terrascale

import (
	"encoding"
	"encoding/json"
	"reflect"
	"strconv"
	"strings"
	"sync"
)

type fdKind uint8

const (
	fdString fdKind = iota
	fdBool
	fdInt
	fdUint
	fdFloat
	fdAny
	fdPtr
	fdSlice
	fdStrings
	fdMap
	fdDocument
	fdStruct
	fdRaw
)

type fdField struct {
	name  string
	index int
	plan  *fdPlan
}

type fdPlan struct {
	kind    fdKind
	bits    int
	typ     reflect.Type
	elemTyp reflect.Type
	elem    *fdPlan
	fields  []fdField
}

var (
	fdCache           sync.Map
	fdUnmarshaler     = reflect.TypeFor[json.Unmarshaler]()
	fdTextUnmarshaler = reflect.TypeFor[encoding.TextUnmarshaler]()
	fdStringsType     = reflect.TypeFor[[]string]()
	fdDocumentType    = reflect.TypeFor[map[string]any]()
	fdRawType         = reflect.TypeFor[json.RawMessage]()
	fdNumberType      = reflect.TypeFor[json.Number]()
	fdBoolType        = reflect.TypeFor[bool]()
	fdIntType         = reflect.TypeFor[int]()
	fdInt64Type       = reflect.TypeFor[int64]()
	fdUint64Type      = reflect.TypeFor[uint64]()
	fdFloat64Type     = reflect.TypeFor[float64]()
	fdStringType      = reflect.TypeFor[string]()
)

func fdPlanFor(t reflect.Type) *fdPlan {
	if cached, ok := fdCache.Load(t); ok {
		plan, _ := cached.(*fdPlan)
		return plan
	}
	plan := fdBuild(t, map[reflect.Type]bool{})
	fdCache.Store(t, plan)
	return plan
}

func fdCustom(t reflect.Type) bool {
	return t.Implements(fdUnmarshaler) || t.Implements(fdTextUnmarshaler) || reflect.PointerTo(t).Implements(fdUnmarshaler) || reflect.PointerTo(t).Implements(fdTextUnmarshaler)
}

func fdBuild(t reflect.Type, visiting map[reflect.Type]bool) *fdPlan {
	if visiting[t] {
		return nil
	}
	if t == fdRawType {
		return &fdPlan{typ: t, kind: fdRaw}
	}
	if fdCustom(t) {
		return nil
	}
	plan := &fdPlan{typ: t}
	switch t.Kind() {
	case reflect.String:
		if t == fdNumberType {
			return nil
		}
		plan.kind = fdString
	case reflect.Bool:
		plan.kind = fdBool
	case reflect.Int, reflect.Int8, reflect.Int16, reflect.Int32, reflect.Int64:
		plan.kind, plan.bits = fdInt, t.Bits()
	case reflect.Uint, reflect.Uint8, reflect.Uint16, reflect.Uint32, reflect.Uint64, reflect.Uintptr:
		plan.kind, plan.bits = fdUint, t.Bits()
	case reflect.Float32, reflect.Float64:
		plan.kind, plan.bits = fdFloat, t.Bits()
	case reflect.Interface:
		if t.NumMethod() != 0 {
			return nil
		}
		plan.kind = fdAny
	case reflect.Pointer:
		visiting[t] = true
		plan.kind, plan.elemTyp, plan.elem = fdPtr, t.Elem(), fdBuild(t.Elem(), visiting)
		delete(visiting, t)
		if plan.elem == nil {
			return nil
		}
	case reflect.Slice:
		if t == fdStringsType {
			plan.kind = fdStrings
			return plan
		}
		if t.Elem().Kind() == reflect.Uint8 {
			return nil
		}
		visiting[t] = true
		plan.kind, plan.elemTyp, plan.elem = fdSlice, t.Elem(), fdBuild(t.Elem(), visiting)
		delete(visiting, t)
		if plan.elem == nil {
			return nil
		}
	case reflect.Map:
		if t == fdDocumentType {
			plan.kind = fdDocument
			return plan
		}
		if t.Key().Kind() != reflect.String || fdCustom(t.Key()) {
			return nil
		}
		visiting[t] = true
		plan.kind, plan.elemTyp, plan.elem = fdMap, t.Elem(), fdBuild(t.Elem(), visiting)
		delete(visiting, t)
		if plan.elem == nil {
			return nil
		}
	case reflect.Struct:
		visiting[t] = true
		defer delete(visiting, t)
		plan.kind = fdStruct
		if !fdStructFields(plan, t, visiting) {
			return nil
		}
	default:
		return nil
	}
	return plan
}

func fdStructFields(plan *fdPlan, t reflect.Type, visiting map[reflect.Type]bool) bool {
	if t.NumField() > 64 {
		return false
	}
	for i := range t.NumField() {
		f := t.Field(i)
		if f.Anonymous {
			return false
		}
		if !f.IsExported() {
			continue
		}
		tag := f.Tag.Get("json")
		if tag == "-" {
			continue
		}
		name, opts, _ := strings.Cut(tag, ",")
		if opts != "" && strings.Contains(","+opts+",", ",string,") {
			return false
		}
		if name == "" {
			name = f.Name
		} else if !fdPlainName(name) {
			return false
		}
		for _, other := range plan.fields {
			if fdLooseEqual(other.name, name) {
				return false
			}
		}
		sub := fdBuild(f.Type, visiting)
		if sub == nil {
			return false
		}
		plan.fields = append(plan.fields, fdField{name: name, index: i, plan: sub})
	}
	return true
}

func fdLooseEqual(a, b string) bool {
	if strings.EqualFold(a, b) {
		return true
	}
	if strings.IndexAny(a, "_-") < 0 && strings.IndexAny(b, "_-") < 0 {
		return false
	}
	return strings.EqualFold(jsonKeyStripper.Replace(a), jsonKeyStripper.Replace(b))
}

func fdPlainName(name string) bool {
	for i := 0; i < len(name); i++ {
		c := name[i]
		if !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '_' || c == '-') {
			return false
		}
	}
	return true
}

func parseFastInt(b []byte, bits int) (int64, bool) {
	if len(b) == 0 {
		return 0, false
	}
	neg := false
	i := 0
	if b[0] == '-' {
		neg = true
		i = 1
		if len(b) == 1 {
			return 0, false
		}
	}
	digits := len(b) - i
	if digits > 18 {
		return 0, false
	}
	if digits > 1 && b[i] == '0' {
		return 0, false
	}
	var n int64
	for ; i < len(b); i++ {
		c := b[i]
		if c < '0' || c > '9' {
			return 0, false
		}
		n = n*10 + int64(c-'0')
	}
	if neg {
		n = -n
	}
	if bits < 64 {
		shift := 64 - bits
		if (n<<shift)>>shift != n {
			return 0, false
		}
	}
	return n, true
}

func parseFastUint(b []byte, bits int) (uint64, bool) {
	if len(b) == 0 || len(b) > 19 {
		return 0, false
	}
	if len(b) > 1 && b[0] == '0' {
		return 0, false
	}
	var n uint64
	for _, c := range b {
		if c < '0' || c > '9' {
			return 0, false
		}
		n = n*10 + uint64(c-'0')
	}
	if bits < 64 && (n>>bits) != 0 {
		return 0, false
	}
	return n, true
}

func (pl *fdPlan) decode(p *fastJSON, v reflect.Value, depth int) bool {
	if depth > fastJSONMaxDepth {
		return false
	}
	if p.i < len(p.b) && p.b[p.i] <= ' ' {
		p.space()
	}
	if p.i >= len(p.b) {
		return false
	}
	c := p.b[p.i]
	if c == 'n' {
		if _, ok := p.literal("null", nil); !ok {
			return false
		}
		switch pl.kind {
		case fdAny, fdPtr, fdSlice, fdStrings, fdMap, fdDocument:
			v.SetZero()
		case fdRaw:
			v.SetBytes(json.RawMessage("null"))
		}
		return true
	}
	switch pl.kind {
	case fdString:
		s, ok := "", c == '"'
		if ok {
			s, ok = p.str()
		}
		if ok {
			v.SetString(s)
		}
		return ok
	case fdBool:
		if c == 't' {
			_, ok := p.literal("true", nil)
			if ok {
				v.SetBool(true)
			}
			return ok
		}
		if c == 'f' {
			_, ok := p.literal("false", nil)
			if ok {
				v.SetBool(false)
			}
			return ok
		}
		return false
	case fdInt, fdUint, fdFloat:
		return pl.number(p, v)
	case fdAny:
		x, ok := p.value(depth)
		if ok && x != nil {
			v.Set(reflect.ValueOf(x))
		}
		return ok
	case fdPtr:
		return pl.decodePtr(p, v, c, depth)
	case fdStrings:
		return c == '[' && pl.strings(p, v)
	case fdDocument:
		if c != '{' {
			return false
		}
		x, ok := p.object(depth)
		if ok {
			v.Set(reflect.ValueOf(x))
		}
		return ok
	case fdSlice:
		return c == '[' && pl.slice(p, v, depth)
	case fdMap:
		return c == '{' && pl.mapping(p, v, depth)
	case fdStruct:
		return c == '{' && pl.object(p, v, depth)
	case fdRaw:
		start := p.i
		if !p.skip(depth) {
			return false
		}
		raw := make(json.RawMessage, p.i-start)
		copy(raw, p.b[start:p.i])
		v.SetBytes(raw)
		return true
	}
	return false
}

func (pl *fdPlan) decodePtr(p *fastJSON, v reflect.Value, c byte, depth int) bool {
	switch pl.elemTyp {
	case fdBoolType:
		var b bool
		if c == 't' {
			if _, ok := p.literal("true", nil); !ok {
				return false
			}
			b = true
		} else if c == 'f' {
			if _, ok := p.literal("false", nil); !ok {
				return false
			}
		} else {
			return false
		}
		v.Set(reflect.ValueOf(&b))
		return true
	case fdInt64Type:
		n, ok := p.readInt(64)
		if !ok {
			return false
		}
		v.Set(reflect.ValueOf(&n))
		return true
	case fdIntType:
		n, ok := p.readInt(pl.elem.bits)
		if !ok {
			return false
		}
		iv := int(n)
		v.Set(reflect.ValueOf(&iv))
		return true
	case fdStringType:
		if c != '"' {
			return false
		}
		s, ok := p.str()
		if !ok {
			return false
		}
		v.Set(reflect.ValueOf(&s))
		return true
	case fdFloat64Type:
		f, ok := p.readFloat(64)
		if !ok {
			return false
		}
		v.Set(reflect.ValueOf(&f))
		return true
	}
	e := reflect.New(pl.elemTyp)
	if !pl.elem.decode(p, e.Elem(), depth+1) {
		return false
	}
	v.Set(e)
	return true
}

func (p *fastJSON) readInt(bits int) (int64, bool) {
	start := p.i
	b := p.b
	if start >= len(b) {
		return 0, false
	}
	i := start
	if b[i] == '-' {
		i++
	}
	if i >= len(b) || b[i] < '0' || b[i] > '9' {
		return 0, false
	}
	for i < len(b) && b[i] >= '0' && b[i] <= '9' {
		i++
	}
	if i < len(b) && (b[i] == '.' || b[i] == 'e' || b[i] == 'E') {
		return 0, false
	}
	p.i = i
	raw := b[start:i]
	if n, ok := parseFastInt(raw, bits); ok {
		return n, true
	}
	n, err := strconv.ParseInt(string(raw), 10, bits)
	return n, err == nil
}

func (p *fastJSON) readFloat(bits int) (float64, bool) {
	start := p.i
	end, _, ok := p.scanNumber()
	if !ok {
		return 0, false
	}
	p.i = end
	f, err := strconv.ParseFloat(string(p.b[start:end]), bits)
	return f, err == nil
}

func (p *fastJSON) readUint(bits int) (uint64, bool) {
	start := p.i
	b := p.b
	if start >= len(b) || b[start] < '0' || b[start] > '9' {
		return 0, false
	}
	i := start
	for i < len(b) && b[i] >= '0' && b[i] <= '9' {
		i++
	}
	if i < len(b) && (b[i] == '.' || b[i] == 'e' || b[i] == 'E') {
		return 0, false
	}
	p.i = i
	raw := b[start:i]
	if n, ok := parseFastUint(raw, bits); ok {
		return n, true
	}
	n, err := strconv.ParseUint(string(raw), 10, bits)
	return n, err == nil
}

func (pl *fdPlan) number(p *fastJSON, v reflect.Value) bool {
	switch pl.kind {
	case fdInt:
		n, ok := p.readInt(pl.bits)
		if ok {
			v.SetInt(n)
		}
		return ok
	case fdUint:
		n, ok := p.readUint(pl.bits)
		if ok {
			v.SetUint(n)
		}
		return ok
	}
	f, ok := p.readFloat(pl.bits)
	if ok {
		v.SetFloat(f)
	}
	return ok
}

func (pl *fdPlan) strings(p *fastJSON, v reflect.Value) bool {
	b := p.b
	p.i++
	if p.i < len(b) && b[p.i] <= ' ' {
		p.space()
	}
	if p.i < len(b) && b[p.i] == ']' {
		p.i++
		v.Set(reflect.MakeSlice(pl.typ, 0, 0))
		return true
	}
	scratch := p.strScratch[:0]
	for {
		if p.i < len(b) && b[p.i] <= ' ' {
			p.space()
		}
		if p.i >= len(b) || b[p.i] != '"' {
			return false
		}
		s, ok := p.str()
		if !ok {
			return false
		}
		scratch = append(scratch, s)
		if p.i < len(b) && b[p.i] == ',' {
			p.i++
			continue
		}
		if p.i < len(b) && b[p.i] == ']' {
			p.i++
			break
		}
		if p.eat(',') {
			continue
		}
		if !p.eat(']') {
			return false
		}
		break
	}
	p.strScratch = scratch
	dst := reflect.MakeSlice(pl.typ, len(scratch), len(scratch))
	for i, item := range scratch {
		dst.Index(i).SetString(item)
	}
	v.Set(dst)
	return true
}

func (pl *fdPlan) slice(p *fastJSON, v reflect.Value, depth int) bool {
	b := p.b
	p.i++
	if p.i < len(b) && b[p.i] <= ' ' {
		p.space()
	}
	if p.i < len(b) && b[p.i] == ']' {
		p.i++
		v.Set(reflect.MakeSlice(pl.typ, 0, 0))
		return true
	}
	curCap := 8
	if pl.elem.kind == fdStruct {
		if est := (len(b) - p.i) / 160; est > curCap {
			if est > 256 {
				est = 256
			}
			curCap = est
		}
	}
	buf := reflect.MakeSlice(pl.typ, curCap, curCap)
	n := 0
	elemPlan := pl.elem
	elemDepth := depth + 1
	for {
		if n == curCap {
			newCap := curCap * 2
			grown := reflect.MakeSlice(pl.typ, newCap, newCap)
			reflect.Copy(grown, buf)
			buf = grown
			curCap = newCap
		}
		if p.i < len(b) && b[p.i] <= ' ' {
			p.space()
		}
		if !elemPlan.decode(p, buf.Index(n), elemDepth) {
			return false
		}
		n++
		if p.i < len(b) {
			c := b[p.i]
			if c == ',' {
				p.i++
				continue
			}
			if c == ']' {
				p.i++
				v.Set(buf.Slice(0, n))
				return true
			}
		}
		if p.eat(',') {
			continue
		}
		if p.eat(']') {
			v.Set(buf.Slice(0, n))
			return true
		}
		return false
	}
}

func (pl *fdPlan) mapping(p *fastJSON, v reflect.Value, depth int) bool {
	out := reflect.MakeMap(pl.typ)
	keyType := pl.typ.Key()
	elemType := pl.elemTyp
	elemPlan := pl.elem
	ok := p.members(func(key string) bool {
		k := reflect.ValueOf(key).Convert(keyType)
		if out.MapIndex(k).IsValid() {
			return false
		}
		e := reflect.New(elemType).Elem()
		if !elemPlan.decode(p, e, depth+1) {
			return false
		}
		out.SetMapIndex(k, e)
		return true
	})
	if ok {
		v.Set(out)
	}
	return ok
}

func fdScanKey(p *fastJSON) ([]byte, bool) {
	b := p.b
	if p.i >= len(b) || b[p.i] != '"' {
		return nil, false
	}
	start := p.i + 1
	for j := start; j < len(b); j++ {
		c := b[j]
		if c == '"' {
			p.i = j + 1
			return b[start:j], true
		}
		if c == '\\' || c < 0x20 || c >= 0x80 {
			break
		}
	}
	s, ok := p.str()
	return []byte(s), ok
}

func (p *fastJSON) skipWS() {
	if p.i < len(p.b) && p.b[p.i] <= ' ' {
		p.space()
	}
}

func (p *fastJSON) eatFast(c byte) bool {
	if p.i < len(p.b) && p.b[p.i] == c {
		p.i++
		return true
	}
	return p.eat(c)
}

func (pl *fdPlan) object(p *fastJSON, v reflect.Value, depth int) bool {
	if depth > fastJSONMaxDepth {
		return false
	}
	b := p.b
	p.i++
	p.skipWS()
	if p.i < len(b) && b[p.i] == '}' {
		p.i++
		return true
	}
	fields := pl.fields
	var seen uint64
	next := 0
	for {
		key, ok := fdScanKey(p)
		if !ok || !p.eatFast(':') {
			return false
		}
		p.skipWS()
		idx := -1
		if next < len(fields) && fields[next].name == string(key) && seen&(1<<next) == 0 {
			idx, next = next, next+1
		} else {
			for i := range fields {
				if fields[i].name == string(key) {
					if seen&(1<<i) != 0 {
						return false
					}
					idx, next = i, i+1
					break
				}
			}
		}
		if idx >= 0 {
			seen |= 1 << idx
			f := &fields[idx]
			fv, fp := v.Field(f.index), f.plan
			switch {
			case fp.kind == fdString && p.i < len(b) && b[p.i] == '"':
				var s string
				s, ok = p.str()
				if ok {
					fv.SetString(s)
				}
			case fp.kind == fdInt && p.i < len(b) && (b[p.i] == '-' || (b[p.i] >= '0' && b[p.i] <= '9')):
				var n int64
				n, ok = p.readInt(fp.bits)
				if ok {
					fv.SetInt(n)
				}
			case fp.kind == fdUint && p.i < len(b) && b[p.i] >= '0' && b[p.i] <= '9':
				var u uint64
				u, ok = p.readUint(fp.bits)
				if ok {
					fv.SetUint(u)
				}
			default:
				ok = fp.decode(p, fv, depth+1)
			}
			if !ok {
				return false
			}
		} else {
			for i := range fields {
				if fdLooseEqual(fields[i].name, string(key)) {
					return false
				}
			}
			if !p.skip(depth + 1) {
				return false
			}
		}
		if p.eatFast(',') {
			p.skipWS()
			continue
		}
		return p.eatFast('}')
	}
}

func fastUnmarshal[T any](raw []byte) (*T, bool) {
	plan := fdPlanFor(reflect.TypeFor[T]())
	if plan == nil {
		return nil, false
	}
	out := new(T)
	p := fastJSON{b: raw}
	if len(raw) >= 1024 {
		var tab [32]string
		p.strTab = &tab
	}
	if !plan.decode(&p, reflect.ValueOf(out).Elem(), 1) || !p.done() {
		return nil, false
	}
	return out, true
}

func fastUnmarshalInto(raw []byte, out any) bool {
	v := reflect.ValueOf(out)
	if v.Kind() != reflect.Pointer || v.IsNil() {
		return false
	}
	elem := v.Elem()
	plan := fdPlanFor(elem.Type())
	if plan == nil {
		return false
	}
	p := fastJSON{b: raw}
	if len(raw) >= 1024 {
		var tab [32]string
		p.strTab = &tab
	}
	if plan.decode(&p, elem, 1) && p.done() {
		return true
	}
	elem.SetZero()
	return false
}
