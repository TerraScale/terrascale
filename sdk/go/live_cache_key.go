package terrascale

import (
	"bytes"
	"encoding/json"
	"math"
	"reflect"
	"slices"
	"strconv"
	"strings"
	"time"
)

type liveDocKey struct {
	id   string
	opts *LiveDocOptions
}

type liveSearchKey struct {
	query string
	opts  *LiveSearchOptions
}

type canonKV struct {
	k string
	v any
}

func liveCacheKey(kind, collection string, payload any) string {
	b := make([]byte, 0, 96)
	b = appendJSONString(b, kind)
	b = append(b, ':')
	b = appendJSONString(b, collection)
	if payload == nil {
		return string(b)
	}
	b = append(b, ':')
	var stack []uintptr
	b = appendCanonical(b, payload, &stack)
	return string(b)
}

func appendCanonObject(b []byte, kvs []canonKV, stack *[]uintptr) []byte {
	b = append(b, '{')
	for i, kv := range kvs {
		if i > 0 {
			b = append(b, ',')
		}
		b = appendJSONString(b, kv.k)
		b = append(b, ':')
		b = appendCanonical(b, kv.v, stack)
	}
	return append(b, '}')
}

func canonFloat(b []byte, f float64) []byte {
	switch {
	case math.IsNaN(f):
		return append(b, "#NaN"...)
	case math.IsInf(f, 1):
		return append(b, "#Infinity"...)
	case math.IsInf(f, -1):
		return append(b, "#-Infinity"...)
	case f == 0:
		return append(b, '0')
	}
	out, _ := appendJSONFloat(b, f, 64)
	return out
}

func canonEnter(stack *[]uintptr, p uintptr) bool {
	if p == 0 {
		return true
	}
	if slices.Contains(*stack, p) {
		return false
	}
	*stack = append(*stack, p)
	return true
}

func canonLeave(stack *[]uintptr, p uintptr) {
	if p != 0 {
		*stack = (*stack)[:len(*stack)-1]
	}
}

func appendCanonical(b []byte, v any, stack *[]uintptr) []byte {
	switch x := v.(type) {
	case nil:
		return append(b, "null"...)
	case string:
		return appendJSONString(b, x)
	case bool:
		return strconv.AppendBool(b, x)
	case int:
		return strconv.AppendInt(b, int64(x), 10)
	case int8:
		return strconv.AppendInt(b, int64(x), 10)
	case int16:
		return strconv.AppendInt(b, int64(x), 10)
	case int32:
		return strconv.AppendInt(b, int64(x), 10)
	case int64:
		return strconv.AppendInt(b, x, 10)
	case uint:
		return strconv.AppendUint(b, uint64(x), 10)
	case uint8:
		return strconv.AppendUint(b, uint64(x), 10)
	case uint16:
		return strconv.AppendUint(b, uint64(x), 10)
	case uint32:
		return strconv.AppendUint(b, uint64(x), 10)
	case uint64:
		return strconv.AppendUint(b, x, 10)
	case float32:
		return canonFloat(b, float64(x))
	case float64:
		return canonFloat(b, x)
	case json.Number:
		return append(b, x...)
	case time.Time:
		return appendJSONString(b, FormatTime(x))
	case *time.Time:
		if x == nil {
			return append(b, "null"...)
		}
		return appendJSONString(b, FormatTime(*x))
	case *int:
		if x == nil {
			return append(b, "null"...)
		}
		return strconv.AppendInt(b, int64(*x), 10)
	case *bool:
		if x == nil {
			return append(b, "null"...)
		}
		return strconv.AppendBool(b, *x)
	case []string:
		b = append(b, '[')
		for i, s := range x {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendJSONString(b, s)
		}
		return append(b, ']')
	case []any:
		var p uintptr
		if len(x) > 0 {
			p = uintptr(reflect.ValueOf(x).Pointer())
		}
		if !canonEnter(stack, p) {
			return append(b, "#cycle"...)
		}
		b = append(b, '[')
		for i, item := range x {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendCanonical(b, item, stack)
		}
		canonLeave(stack, p)
		return append(b, ']')
	case map[string]any:
		return appendCanonMap(b, x, stack)
	case FilterNode:
		return appendCanonFilter(b, &x, stack)
	case *FilterNode:
		if x == nil {
			return append(b, "null"...)
		}
		return appendCanonFilter(b, x, stack)
	case []FilterNode:
		b = append(b, '[')
		for i := range x {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendCanonFilter(b, &x[i], stack)
		}
		return append(b, ']')
	case SortSpec:
		return appendCanonObject(b, canonSortKVs(x), stack)
	case []SortSpec:
		b = append(b, '[')
		for i := range x {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendCanonObject(b, canonSortKVs(x[i]), stack)
		}
		return append(b, ']')
	case IncludeSpec:
		return appendCanonObject(b, canonIncludeKVs(&x), stack)
	case []IncludeSpec:
		b = append(b, '[')
		for i := range x {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendCanonObject(b, canonIncludeKVs(&x[i]), stack)
		}
		return append(b, ']')
	case AggregateMetric:
		return appendCanonObject(b, canonMetricKVs(x), stack)
	case []AggregateMetric:
		b = append(b, '[')
		for i := range x {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendCanonObject(b, canonMetricKVs(x[i]), stack)
		}
		return append(b, ']')
	case LiveQueryOptions:
		return appendCanonObject(b, canonQueryKVs(&x), stack)
	case *LiveQueryOptions:
		if x == nil {
			return append(b, "null"...)
		}
		return appendCanonObject(b, canonQueryKVs(x), stack)
	case LiveAggregateOptions:
		return appendCanonObject(b, canonAggregateKVs(&x), stack)
	case *LiveAggregateOptions:
		if x == nil {
			return append(b, "null"...)
		}
		return appendCanonObject(b, canonAggregateKVs(x), stack)
	case liveDocKey:
		return appendCanonObject(b, canonDocKVs(x), stack)
	case liveSearchKey:
		return appendCanonObject(b, canonSearchKVs(x), stack)
	}
	return appendCanonFallback(b, v, stack)
}

func appendCanonMap(b []byte, m map[string]any, stack *[]uintptr) []byte {
	var p uintptr
	if m != nil {
		p = uintptr(reflect.ValueOf(m).Pointer())
	}
	if !canonEnter(stack, p) {
		return append(b, "#cycle"...)
	}
	keys := make([]string, 0, len(m))
	for k := range m {
		keys = append(keys, k)
	}
	slices.Sort(keys)
	b = append(b, '{')
	for i, k := range keys {
		if i > 0 {
			b = append(b, ',')
		}
		b = appendJSONString(b, k)
		b = append(b, ':')
		b = appendCanonical(b, m[k], stack)
	}
	canonLeave(stack, p)
	return append(b, '}')
}

func appendCanonFallback(b []byte, v any, stack *[]uintptr) []byte {
	data, err := marshalJSON(v)
	if err != nil {
		return append(b, "#invalid"...)
	}
	dec := json.NewDecoder(bytes.NewReader(data))
	dec.UseNumber()
	var decoded any
	if dec.Decode(&decoded) != nil {
		return append(b, "#invalid"...)
	}
	return appendCanonical(b, decoded, stack)
}

func appendCanonFilter(b []byte, n *FilterNode, stack *[]uintptr) []byte {
	kvs := make([]canonKV, 0, 8)
	if len(n.Args) > 0 {
		kvs = append(kvs, canonKV{"args", n.Args})
	}
	if len(n.Children) > 0 {
		kvs = append(kvs, canonKV{"children", n.Children})
	}
	if n.Field != "" {
		kvs = append(kvs, canonKV{"field", n.Field})
	}
	if len(n.Fields) > 0 {
		kvs = append(kvs, canonKV{"fields", n.Fields})
	}
	kvs = append(kvs, canonKV{"op", string(n.Op)})
	if n.RelationFilter != nil {
		kvs = append(kvs, canonKV{"relationFilter", n.RelationFilter})
	}
	if n.RelationName != "" {
		kvs = append(kvs, canonKV{"relationName", n.RelationName})
	}
	if n.HasValue || n.Value != nil {
		kvs = append(kvs, canonKV{"value", n.Value})
	}
	return appendCanonObject(b, kvs, stack)
}

func canonSortDir(d SortDirection) string {
	if d == "" {
		return "asc"
	}
	return strings.ToLower(string(d))
}

func canonSortKVs(s SortSpec) []canonKV {
	dir := canonSortDir(s.Direction)
	if s.Expr != nil {
		return []canonKV{{"direction", dir}, {"expr", s.Expr}}
	}
	return []canonKV{{"direction", dir}, {"field", s.Field}}
}

func canonIncludeKVs(in *IncludeSpec) []canonKV {
	kvs := make([]canonKV, 0, 6)
	if in.As != "" {
		kvs = append(kvs, canonKV{"as", in.As})
	}
	if len(in.Include) > 0 {
		kvs = append(kvs, canonKV{"include", in.Include})
	}
	if in.Limit != nil {
		kvs = append(kvs, canonKV{"limit", in.Limit})
	}
	kvs = append(kvs, canonKV{"relation", in.Relation})
	if len(in.Sort) > 0 {
		kvs = append(kvs, canonKV{"sort", in.Sort})
	}
	if in.Where != nil {
		kvs = append(kvs, canonKV{"where", in.Where})
	}
	return kvs
}

func canonMetricKVs(m AggregateMetric) []canonKV {
	fn := strings.ToLower(string(m.Function))
	if m.Expr != nil {
		return []canonKV{{"as", m.As}, {"expr", m.Expr}, {"function", fn}}
	}
	if m.Field == "" {
		return []canonKV{{"as", m.As}, {"function", fn}}
	}
	return []canonKV{{"as", m.As}, {"field", m.Field}, {"function", fn}}
}

func canonQueryKVs(o *LiveQueryOptions) []canonKV {
	kvs := make([]canonKV, 0, 6)
	if len(o.Include) > 0 {
		kvs = append(kvs, canonKV{"include", o.Include})
	}
	if o.Limit != nil {
		kvs = append(kvs, canonKV{"limit", o.Limit})
	}
	if len(o.Select) > 0 {
		kvs = append(kvs, canonKV{"select", o.Select})
	}
	if len(o.Sort) > 0 {
		kvs = append(kvs, canonKV{"sort", o.Sort})
	}
	if o.Total {
		kvs = append(kvs, canonKV{"total", true})
	}
	if o.Where != nil {
		kvs = append(kvs, canonKV{"where", o.Where})
	}
	return kvs
}

func canonAggregateKVs(o *LiveAggregateOptions) []canonKV {
	kvs := make([]canonKV, 0, 9)
	if o.Cursor != "" {
		kvs = append(kvs, canonKV{"cursor", o.Cursor})
	}
	if o.Explain {
		kvs = append(kvs, canonKV{"explain", true})
	}
	if len(o.GroupBy) > 0 {
		kvs = append(kvs, canonKV{"groupBy", o.GroupBy})
	}
	if o.Having != nil {
		kvs = append(kvs, canonKV{"having", o.Having})
	}
	if o.Limit != nil {
		kvs = append(kvs, canonKV{"limit", o.Limit})
	}
	if len(o.Metrics) > 0 {
		kvs = append(kvs, canonKV{"metrics", o.Metrics})
	}
	if o.Numbers != "" {
		kvs = append(kvs, canonKV{"numbers", strings.ToLower(string(o.Numbers))})
	}
	if len(o.Sort) > 0 {
		kvs = append(kvs, canonKV{"sort", o.Sort})
	}
	if o.Where != nil {
		kvs = append(kvs, canonKV{"where", o.Where})
	}
	return kvs
}

func canonDocKVs(k liveDocKey) []canonKV {
	kvs := make([]canonKV, 0, 3)
	kvs = append(kvs, canonKV{"id", k.id})
	if k.opts != nil {
		if len(k.opts.Include) > 0 {
			kvs = append(kvs, canonKV{"include", k.opts.Include})
		}
		if len(k.opts.Select) > 0 {
			kvs = append(kvs, canonKV{"select", k.opts.Select})
		}
	}
	return kvs
}

func canonSearchKVs(k liveSearchKey) []canonKV {
	kvs := make([]canonKV, 0, 6)
	var o LiveSearchOptions
	if k.opts != nil {
		o = *k.opts
	}
	if len(o.Include) > 0 {
		kvs = append(kvs, canonKV{"include", o.Include})
	}
	if o.IncludeTotal != nil {
		kvs = append(kvs, canonKV{"includeTotal", o.IncludeTotal})
	}
	if o.Limit != nil {
		kvs = append(kvs, canonKV{"limit", o.Limit})
	}
	kvs = append(kvs, canonKV{"query", k.query})
	if len(o.Select) > 0 {
		kvs = append(kvs, canonKV{"select", o.Select})
	}
	if o.Where != nil {
		kvs = append(kvs, canonKV{"where", o.Where})
	}
	return kvs
}
