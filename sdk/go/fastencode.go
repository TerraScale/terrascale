package terrascale

import (
	"encoding"
	"encoding/json"
	"math"
	"reflect"
	"slices"
	"strconv"
	"strings"
	"sync"
	"unicode/utf8"
)

type feKind uint8

const (
	feString feKind = iota
	feBool
	feInt
	feUint
	feFloat
	feAny
	fePtr
	feSlice
	feStrings
	feMap
	feMapAny
	feStruct
)

type feField struct {
	firstPrefix string
	prefix      string
	index       int
	omitEmpty   bool
	plan        *fePlan
}

type fePlan struct {
	kind   feKind
	bits   int
	typ    reflect.Type
	elem   *fePlan
	fields []feField
}

const feHex = "0123456789abcdef"

var (
	feCache         sync.Map
	feMarshaler     = reflect.TypeFor[json.Marshaler]()
	feTextMarshaler = reflect.TypeFor[encoding.TextMarshaler]()
	feStringsType   = reflect.TypeFor[[]string]()
	feMapAnyType    = reflect.TypeFor[map[string]any]()
	feNumberType    = reflect.TypeFor[json.Number]()
	feBufPool       = sync.Pool{New: func() any {
		b := make([]byte, 0, 1024)
		return &b
	}}
)

func feGetBuf() *[]byte {
	bp := feBufPool.Get().(*[]byte)
	*bp = (*bp)[:0]
	return bp
}

func fePutBuf(bp *[]byte) {
	if cap(*bp) > maxPooledBuffer {
		return
	}
	feBufPool.Put(bp)
}

func fePlanFor(t reflect.Type) *fePlan {
	if cached, ok := feCache.Load(t); ok {
		plan, _ := cached.(*fePlan)
		return plan
	}
	plan := feBuild(t, map[reflect.Type]bool{})
	feCache.Store(t, plan)
	return plan
}

func feCustom(t reflect.Type) bool {
	return t.Implements(feMarshaler) || t.Implements(feTextMarshaler) || reflect.PointerTo(t).Implements(feMarshaler) || reflect.PointerTo(t).Implements(feTextMarshaler)
}

func feBuild(t reflect.Type, visiting map[reflect.Type]bool) *fePlan {
	if visiting[t] || feCustom(t) {
		return nil
	}
	plan := &fePlan{typ: t}
	switch t.Kind() {
	case reflect.String:
		if t == feNumberType {
			return nil
		}
		plan.kind = feString
	case reflect.Bool:
		plan.kind = feBool
	case reflect.Int, reflect.Int8, reflect.Int16, reflect.Int32, reflect.Int64:
		plan.kind, plan.bits = feInt, t.Bits()
	case reflect.Uint, reflect.Uint8, reflect.Uint16, reflect.Uint32, reflect.Uint64, reflect.Uintptr:
		plan.kind, plan.bits = feUint, t.Bits()
	case reflect.Float32, reflect.Float64:
		plan.kind, plan.bits = feFloat, t.Bits()
	case reflect.Interface:
		if t.NumMethod() != 0 {
			return nil
		}
		plan.kind = feAny
	case reflect.Pointer:
		visiting[t] = true
		plan.kind, plan.elem = fePtr, feBuild(t.Elem(), visiting)
		delete(visiting, t)
		if plan.elem == nil {
			return nil
		}
	case reflect.Slice:
		if t == feStringsType {
			plan.kind = feStrings
			return plan
		}
		if t.Elem().Kind() == reflect.Uint8 {
			return nil
		}
		visiting[t] = true
		plan.kind, plan.elem = feSlice, feBuild(t.Elem(), visiting)
		delete(visiting, t)
		if plan.elem == nil {
			return nil
		}
	case reflect.Map:
		if t == feMapAnyType {
			plan.kind = feMapAny
			return plan
		}
		if t.Key().Kind() != reflect.String || feCustom(t.Key()) {
			return nil
		}
		visiting[t] = true
		plan.kind, plan.elem = feMap, feBuild(t.Elem(), visiting)
		delete(visiting, t)
		if plan.elem == nil {
			return nil
		}
	case reflect.Struct:
		visiting[t] = true
		defer delete(visiting, t)
		plan.kind = feStruct
		if !feStructFields(plan, t, visiting) {
			return nil
		}
	default:
		return nil
	}
	return plan
}

func feStructFields(plan *fePlan, t reflect.Type, visiting map[reflect.Type]bool) bool {
	seen := make(map[string]struct{}, t.NumField())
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
		omitEmpty := false
		for opts != "" {
			var opt string
			opt, opts, _ = strings.Cut(opts, ",")
			switch opt {
			case "":
			case "omitempty":
				omitEmpty = true
			default:
				return false
			}
		}
		if name == "" {
			name = f.Name
		} else if !fdPlainName(name) {
			return false
		}
		if _, dup := seen[name]; dup {
			return false
		}
		seen[name] = struct{}{}
		sub := feBuild(f.Type, visiting)
		if sub == nil {
			return false
		}
		quoted := "\"" + name + "\":"
		plan.fields = append(plan.fields, feField{
			firstPrefix: quoted,
			prefix:      "," + quoted,
			index:       i,
			omitEmpty:   omitEmpty,
			plan:        sub,
		})
	}
	return true
}

func feAppendRaw(dst []byte, raw json.RawMessage) ([]byte, bool) {
	if raw == nil {
		return append(dst, "null"...), true
	}
	p := fastJSON{b: raw}
	if !p.skip(0) || p.i != len(raw) {
		return dst, false
	}
	return append(dst, raw...), true
}

func feAppendString(dst []byte, s string) ([]byte, bool) {
	dst = append(dst, '"')
	start := 0
	for i := 0; i < len(s); {
		b := s[i]
		if b < utf8.RuneSelf {
			if b >= 0x20 && b != '\\' && b != '"' {
				i = plainTextEnd(s, i+1)
				continue
			}
			if b == '\b' || b == '\f' {
				return dst, false
			}
			if start < i {
				dst = append(dst, s[start:i]...)
			}
			switch b {
			case '\\', '"':
				dst = append(dst, '\\', b)
			case '\n':
				dst = append(dst, '\\', 'n')
			case '\r':
				dst = append(dst, '\\', 'r')
			case '\t':
				dst = append(dst, '\\', 't')
			default:
				dst = append(dst, '\\', 'u', '0', '0', feHex[b>>4], feHex[b&0xF])
			}
			i++
			start = i
			continue
		}
		r, size := utf8.DecodeRuneInString(s[i:])
		if r == utf8.RuneError && size == 1 {
			return dst, false
		}
		if r == '\u2028' || r == '\u2029' {
			if start < i {
				dst = append(dst, s[start:i]...)
			}
			dst = append(dst, '\\', 'u', '2', '0', '2', feHex[r&0xF])
			i += size
			start = i
			continue
		}
		i += size
	}
	if start < len(s) {
		dst = append(dst, s[start:]...)
	}
	return append(dst, '"'), true
}

func feAppendFloat(dst []byte, f float64, bits int) ([]byte, bool) {
	if math.IsInf(f, 0) || math.IsNaN(f) {
		return dst, false
	}
	abs := math.Abs(f)
	fmt := byte('f')
	if abs != 0 && (bits == 64 && (abs < 1e-6 || abs >= 1e21) || bits == 32 && (float32(abs) < 1e-6 || float32(abs) >= 1e21)) {
		fmt = 'e'
	}
	dst = strconv.AppendFloat(dst, f, fmt, -1, bits)
	if fmt == 'e' {
		n := len(dst)
		if n >= 4 && dst[n-4] == 'e' && dst[n-3] == '-' && dst[n-2] == '0' {
			dst[n-2] = dst[n-1]
			dst = dst[:n-1]
		}
	}
	return dst, true
}

func feAppendStrings(dst []byte, ss []string) ([]byte, bool) {
	if ss == nil {
		return append(dst, "null"...), true
	}
	dst = append(dst, '[')
	var ok bool
	for i, s := range ss {
		if i > 0 {
			dst = append(dst, ',')
		}
		dst, ok = feAppendString(dst, s)
		if !ok {
			return dst, false
		}
	}
	return append(dst, ']'), true
}

func feSortSmallStrings(keys []string) {
	for i := 1; i < len(keys); i++ {
		k := keys[i]
		j := i - 1
		for j >= 0 && keys[j] > k {
			keys[j+1] = keys[j]
			j--
		}
		keys[j+1] = k
	}
}

func feAppendMapAny(dst []byte, m map[string]any, depth int) ([]byte, bool) {
	if depth > fastJSONMaxDepth {
		return dst, false
	}
	if m == nil {
		return append(dst, "null"...), true
	}
	n := len(m)
	if n == 0 {
		return append(dst, "{}"...), true
	}
	var stack [8]string
	var keys []string
	if n <= len(stack) {
		keys = stack[:0]
		for k := range m {
			keys = append(keys, k)
		}
		feSortSmallStrings(keys)
	} else {
		keys = make([]string, 0, n)
		for k := range m {
			keys = append(keys, k)
		}
		slices.Sort(keys)
	}
	dst = append(dst, '{')
	var ok bool
	for i, k := range keys {
		if i > 0 {
			dst = append(dst, ',')
		}
		dst, ok = feAppendString(dst, k)
		if !ok {
			return dst, false
		}
		dst = append(dst, ':')
		dst, ok = feAppendAny(dst, m[k], depth+1)
		if !ok {
			return dst, false
		}
	}
	return append(dst, '}'), true
}

func feAppendAny(dst []byte, v any, depth int) ([]byte, bool) {
	if depth > fastJSONMaxDepth {
		return dst, false
	}
	switch x := v.(type) {
	case nil:
		return append(dst, "null"...), true
	case string:
		return feAppendString(dst, x)
	case bool:
		if x {
			return append(dst, "true"...), true
		}
		return append(dst, "false"...), true
	case int:
		return strconv.AppendInt(dst, int64(x), 10), true
	case int64:
		return strconv.AppendInt(dst, x, 10), true
	case int32:
		return strconv.AppendInt(dst, int64(x), 10), true
	case int16:
		return strconv.AppendInt(dst, int64(x), 10), true
	case int8:
		return strconv.AppendInt(dst, int64(x), 10), true
	case uint:
		return strconv.AppendUint(dst, uint64(x), 10), true
	case uint64:
		return strconv.AppendUint(dst, x, 10), true
	case uint32:
		return strconv.AppendUint(dst, uint64(x), 10), true
	case uint16:
		return strconv.AppendUint(dst, uint64(x), 10), true
	case uint8:
		return strconv.AppendUint(dst, uint64(x), 10), true
	case float64:
		return feAppendFloat(dst, x, 64)
	case float32:
		return feAppendFloat(dst, float64(x), 32)
	case []string:
		return feAppendStrings(dst, x)
	case []any:
		if x == nil {
			return append(dst, "null"...), true
		}
		dst = append(dst, '[')
		var ok bool
		for i, e := range x {
			if i > 0 {
				dst = append(dst, ',')
			}
			dst, ok = feAppendAny(dst, e, depth+1)
			if !ok {
				return dst, false
			}
		}
		return append(dst, ']'), true
	case map[string]any:
		return feAppendMapAny(dst, x, depth)
	case json.RawMessage:
		return feAppendRaw(dst, x)
	}
	rv := reflect.ValueOf(v)
	plan := fePlanFor(rv.Type())
	if plan == nil {
		return dst, false
	}
	return plan.encode(dst, rv, depth+1)
}

func feIsEmpty(kind feKind, v reflect.Value) bool {
	switch kind {
	case feString:
		return v.Len() == 0
	case feBool:
		return !v.Bool()
	case feInt:
		return v.Int() == 0
	case feUint:
		return v.Uint() == 0
	case feFloat:
		return v.Float() == 0
	case fePtr, feAny:
		return v.IsNil()
	case feSlice, feStrings, feMap, feMapAny:
		return v.Len() == 0
	}
	return false
}

func (pl *fePlan) encode(dst []byte, v reflect.Value, depth int) ([]byte, bool) {
	if depth > fastJSONMaxDepth {
		return dst, false
	}
	switch pl.kind {
	case feString:
		return feAppendString(dst, v.String())
	case feBool:
		if v.Bool() {
			return append(dst, "true"...), true
		}
		return append(dst, "false"...), true
	case feInt:
		return strconv.AppendInt(dst, v.Int(), 10), true
	case feUint:
		return strconv.AppendUint(dst, v.Uint(), 10), true
	case feFloat:
		return feAppendFloat(dst, v.Float(), pl.bits)
	case feAny:
		if v.IsNil() {
			return append(dst, "null"...), true
		}
		return feAppendAny(dst, v.Interface(), depth+1)
	case fePtr:
		if v.IsNil() {
			return append(dst, "null"...), true
		}
		return pl.elem.encode(dst, v.Elem(), depth+1)
	case feStrings:
		if v.IsNil() {
			return append(dst, "null"...), true
		}
		n := v.Len()
		dst = append(dst, '[')
		var ok bool
		for i := range n {
			if i > 0 {
				dst = append(dst, ',')
			}
			dst, ok = feAppendString(dst, v.Index(i).String())
			if !ok {
				return dst, false
			}
		}
		return append(dst, ']'), true
	case feSlice:
		if v.IsNil() {
			return append(dst, "null"...), true
		}
		n := v.Len()
		dst = append(dst, '[')
		elemPlan := pl.elem
		var ok bool
		for i := range n {
			if i > 0 {
				dst = append(dst, ',')
			}
			dst, ok = elemPlan.encode(dst, v.Index(i), depth+1)
			if !ok {
				return dst, false
			}
		}
		return append(dst, ']'), true
	case feMapAny:
		if v.IsNil() {
			return append(dst, "null"...), true
		}
		return feAppendMapAny(dst, v.Interface().(map[string]any), depth+1)
	case feMap:
		return pl.encodeMap(dst, v, depth)
	case feStruct:
		return pl.encodeStruct(dst, v, depth)
	}
	return dst, false
}

func (pl *fePlan) encodeMap(dst []byte, v reflect.Value, depth int) ([]byte, bool) {
	if v.IsNil() {
		return append(dst, "null"...), true
	}
	n := v.Len()
	if n == 0 {
		return append(dst, "{}"...), true
	}
	keys := v.MapKeys()
	slices.SortFunc(keys, func(a, b reflect.Value) int {
		as, bs := a.String(), b.String()
		if as < bs {
			return -1
		}
		if as > bs {
			return 1
		}
		return 0
	})
	dst = append(dst, '{')
	elemPlan := pl.elem
	var ok bool
	for i, k := range keys {
		if i > 0 {
			dst = append(dst, ',')
		}
		dst, ok = feAppendString(dst, k.String())
		if !ok {
			return dst, false
		}
		dst = append(dst, ':')
		dst, ok = elemPlan.encode(dst, v.MapIndex(k), depth+1)
		if !ok {
			return dst, false
		}
	}
	return append(dst, '}'), true
}

func (pl *fePlan) encodeStruct(dst []byte, v reflect.Value, depth int) ([]byte, bool) {
	dst = append(dst, '{')
	first := true
	fields := pl.fields
	for i := range fields {
		f := &fields[i]
		fv := v.Field(f.index)
		fp := f.plan
		if f.omitEmpty && feIsEmpty(fp.kind, fv) {
			continue
		}
		if first {
			dst = append(dst, f.firstPrefix...)
			first = false
		} else {
			dst = append(dst, f.prefix...)
		}
		switch fp.kind {
		case feString:
			var ok bool
			dst, ok = feAppendString(dst, fv.String())
			if !ok {
				return dst, false
			}
		case feInt:
			dst = strconv.AppendInt(dst, fv.Int(), 10)
		case feUint:
			dst = strconv.AppendUint(dst, fv.Uint(), 10)
		case feBool:
			if fv.Bool() {
				dst = append(dst, "true"...)
			} else {
				dst = append(dst, "false"...)
			}
		case fePtr:
			if fv.IsNil() {
				dst = append(dst, "null"...)
				continue
			}
			var ok bool
			dst, ok = fp.elem.encode(dst, fv.Elem(), depth+1)
			if !ok {
				return dst, false
			}
		default:
			var ok bool
			dst, ok = fp.encode(dst, fv, depth+1)
			if !ok {
				return dst, false
			}
		}
	}
	return append(dst, '}'), true
}

func fastMarshal(v any) ([]byte, bool) {
	if v == nil {
		return []byte("null"), true
	}
	if m, ok := v.(map[string]any); ok {
		if m == nil {
			return []byte("null"), true
		}
		bp := feGetBuf()
		dst, ok := feAppendMapAny(*bp, m, 0)
		if !ok {
			*bp = dst
			fePutBuf(bp)
			return nil, false
		}
		out := make([]byte, len(dst))
		copy(out, dst)
		*bp = dst
		fePutBuf(bp)
		return out, true
	}
	rv := reflect.ValueOf(v)
	plan := fePlanFor(rv.Type())
	if plan == nil {
		return nil, false
	}
	bp := feGetBuf()
	dst, ok := plan.encode(*bp, rv, 0)
	if !ok {
		*bp = dst
		fePutBuf(bp)
		return nil, false
	}
	out := make([]byte, len(dst))
	copy(out, dst)
	*bp = dst
	fePutBuf(bp)
	return out, true
}
