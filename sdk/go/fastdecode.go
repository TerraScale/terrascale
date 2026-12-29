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
)

type fdField struct {
	name  string
	index int
	plan  *fdPlan
}

type fdPlan struct {
	kind   fdKind
	bits   int
	typ    reflect.Type
	elem   *fdPlan
	fields []fdField
}

var (
	fdCache           sync.Map
	fdUnmarshaler     = reflect.TypeFor[json.Unmarshaler]()
	fdTextUnmarshaler = reflect.TypeFor[encoding.TextUnmarshaler]()
	fdStringsType     = reflect.TypeFor[[]string]()
	fdDocumentType    = reflect.TypeFor[map[string]any]()
	fdNumberType      = reflect.TypeFor[json.Number]()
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
	if visiting[t] || fdCustom(t) {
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
		plan.kind, plan.elem = fdPtr, fdBuild(t.Elem(), visiting)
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
		plan.kind, plan.elem = fdSlice, fdBuild(t.Elem(), visiting)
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
		plan.kind, plan.elem = fdMap, fdBuild(t.Elem(), visiting)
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

func (pl *fdPlan) decode(p *fastJSON, v reflect.Value, depth int) bool {
	if depth > fastJSONMaxDepth {
		return false
	}
	c := p.peek()
	if c == 'n' {
		if _, ok := p.literal("null", nil); !ok {
			return false
		}
		switch pl.kind {
		case fdAny, fdPtr, fdSlice, fdStrings, fdMap, fdDocument:
			v.SetZero()
		}
		return true
	}
	switch pl.kind {
	case fdString:
		s, ok := p.text()
		v.SetString(s)
		return ok
	case fdBool:
		switch c {
		case 't':
			_, ok := p.literal("true", nil)
			v.SetBool(true)
			return ok
		case 'f':
			_, ok := p.literal("false", nil)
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
		e := reflect.New(pl.typ.Elem())
		if !pl.elem.decode(p, e.Elem(), depth+1) {
			return false
		}
		v.Set(e)
		return true
	case fdStrings:
		out := make([]string, 0, 4)
		ok := c == '[' && p.list(func() bool {
			s, ok := p.text()
			out = append(out, s)
			return ok
		})
		v.Set(reflect.ValueOf(out))
		return ok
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
	}
	return false
}

func (pl *fdPlan) number(p *fastJSON, v reflect.Value) bool {
	start := p.i
	end, _, ok := p.scanNumber()
	if !ok {
		return false
	}
	p.i = end
	text := string(p.b[start:end])
	switch pl.kind {
	case fdInt:
		n, err := strconv.ParseInt(text, 10, pl.bits)
		v.SetInt(n)
		return err == nil
	case fdUint:
		n, err := strconv.ParseUint(text, 10, pl.bits)
		v.SetUint(n)
		return err == nil
	}
	f, err := strconv.ParseFloat(text, pl.bits)
	v.SetFloat(f)
	return err == nil
}

func (pl *fdPlan) slice(p *fastJSON, v reflect.Value, depth int) bool {
	out := reflect.MakeSlice(pl.typ, 0, 4)
	zero := reflect.Zero(pl.typ.Elem())
	ok := p.list(func() bool {
		n := out.Len()
		out = reflect.Append(out, zero)
		return pl.elem.decode(p, out.Index(n), depth+1)
	})
	v.Set(out)
	return ok
}

func (pl *fdPlan) mapping(p *fastJSON, v reflect.Value, depth int) bool {
	out := reflect.MakeMap(pl.typ)
	keyType := pl.typ.Key()
	ok := p.members(func(key string) bool {
		k := reflect.ValueOf(key).Convert(keyType)
		if out.MapIndex(k).IsValid() {
			return false
		}
		e := reflect.New(pl.typ.Elem()).Elem()
		if !pl.elem.decode(p, e, depth+1) {
			return false
		}
		out.SetMapIndex(k, e)
		return true
	})
	v.Set(out)
	return ok
}

func (pl *fdPlan) object(p *fastJSON, v reflect.Value, depth int) bool {
	var seen uint64
	next := 0
	return p.membersRaw(func(key []byte) bool {
		if next < len(pl.fields) && pl.fields[next].name == string(key) && seen&(1<<next) == 0 {
			i := next
			next++
			seen |= 1 << i
			return pl.fields[i].plan.decode(p, v.Field(pl.fields[i].index), depth+1)
		}
		for i := range pl.fields {
			f := &pl.fields[i]
			if f.name == string(key) {
				next = i + 1
				if seen&(1<<i) != 0 {
					return false
				}
				seen |= 1 << i
				return f.plan.decode(p, v.Field(f.index), depth+1)
			}
		}
		for i := range pl.fields {
			if fdLooseEqual(pl.fields[i].name, string(key)) {
				return false
			}
		}
		return p.skip(depth + 1)
	})
}

func fastUnmarshal[T any](raw []byte) (*T, bool) {
	plan := fdPlanFor(reflect.TypeFor[T]())
	if plan == nil {
		return nil, false
	}
	out := new(T)
	p := fastJSON{b: raw}
	if !plan.decode(&p, reflect.ValueOf(out).Elem(), 1) || !p.done() {
		return nil, false
	}
	return out, true
}

func fastUnmarshalInto(raw []byte, out any) bool {
	rv := reflect.ValueOf(out)
	if rv.Kind() != reflect.Pointer || rv.IsNil() {
		return false
	}
	elem := rv.Elem()
	plan := fdPlanFor(elem.Type())
	if plan == nil {
		return false
	}
	p := fastJSON{b: raw}
	if plan.decode(&p, elem, 1) && p.done() {
		return true
	}
	elem.SetZero()
	return false
}
