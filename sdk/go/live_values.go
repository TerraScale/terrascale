package terrascale

import (
	"encoding/json"
	"math"
	"reflect"
	"strconv"
	"sync"
)

func shareAggregates(previous, next []LiveAggregateRow) ([]LiveAggregateRow, bool) {
	i := 0
	for i < len(next) && i < len(previous) && sameRecord(previous[i], next[i]) {
		i++
	}
	if previous != nil && i == len(next) && len(previous) == len(next) {
		return previous, false
	}
	rows := make([]LiveAggregateRow, len(next))
	copy(rows, previous[:i])
	for ; i < len(next); i++ {
		if i < len(previous) && sameRecord(previous[i], next[i]) {
			rows[i] = previous[i]
		} else {
			rows[i] = next[i]
		}
	}
	return rows, true
}

func sameRecord(a, b map[string]any) bool {
	if len(a) != len(b) {
		return false
	}
	for key, av := range a {
		bv, ok := b[key]
		if !ok || !sameValue(av, bv) {
			return false
		}
	}
	return true
}

func sameValue(a, b any) bool {
	switch x := a.(type) {
	case nil:
		return b == nil
	case string:
		y, ok := b.(string)
		return ok && x == y
	case bool:
		y, ok := b.(bool)
		return ok && x == y
	case map[string]any:
		y, ok := b.(map[string]any)
		return ok && sameRecord(x, y)
	case []any:
		y, ok := b.([]any)
		if !ok || len(x) != len(y) {
			return false
		}
		for i := range x {
			if !sameValue(x[i], y[i]) {
				return false
			}
		}
		return true
	case float64:
		if y, ok := b.(float64); ok {
			return floatIs(x, y)
		}
	case json.Number:
		if y, ok := b.(json.Number); ok && x == y {
			return true
		}
	}
	xf, ok := numericValue(a)
	if !ok {
		return false
	}
	yf, ok := numericValue(b)
	return ok && floatIs(xf, yf)
}

func numericValue(v any) (float64, bool) {
	switch x := v.(type) {
	case float64:
		return x, true
	case json.Number:
		f, err := strconv.ParseFloat(string(x), 64)
		if err != nil && !math.IsInf(f, 0) {
			return 0, false
		}
		return f, true
	case float32:
		return float64(x), true
	case int:
		return float64(x), true
	case int8:
		return float64(x), true
	case int16:
		return float64(x), true
	case int32:
		return float64(x), true
	case int64:
		return float64(x), true
	case uint:
		return float64(x), true
	case uint8:
		return float64(x), true
	case uint16:
		return float64(x), true
	case uint32:
		return float64(x), true
	case uint64:
		return float64(x), true
	}
	return 0, false
}

func decodeLiveRow[T any](row *LiveRow) (StoredDocument[T], error) {
	var out StoredDocument[T]
	if row == nil {
		return out, validationError("Live row must not be nil.")
	}
	out.ID, out.CreatedAt, out.UpdatedAt = row.ID, row.CreatedAt, row.UpdatedAt
	if target, ok := any(&out.Data).(*Document); ok {
		*target = cloneRecord(row.Data)
		return out, nil
	}
	data, err := marshalJSON(row.Data)
	if err != nil {
		return out, invalidDocumentError("Live row data could not be encoded as JSON: " + err.Error())
	}
	if err := unmarshalExact(data, &out.Data); err != nil {
		return out, parseError("Failed to decode live row "+row.ID+": "+err.Error(), 0, err)
	}
	return out, nil
}

type liveDecodeCache struct {
	mu   sync.Mutex
	typ  reflect.Type
	rows map[*LiveRow]any
}

func decodeCachedRows[T any](c *liveDecodeCache, rows []*LiveRow) ([]StoredDocument[T], error) {
	if _, untyped := any((*T)(nil)).(*Document); untyped {
		return decodeLiveRows[T](rows)
	}
	typ := reflect.TypeFor[T]()
	c.mu.Lock()
	defer c.mu.Unlock()
	previous := c.rows
	if c.typ != typ {
		previous = nil
	}
	next := make(map[*LiveRow]any, len(rows))
	out := make([]StoredDocument[T], len(rows))
	for i, row := range rows {
		if cached, ok := previous[row].(*StoredDocument[T]); ok {
			out[i] = *cached
			next[row] = cached
			continue
		}
		decoded, err := decodeLiveRow[T](row)
		if err != nil {
			return nil, err
		}
		out[i] = decoded
		next[row] = &decoded
	}
	c.typ, c.rows = typ, next
	return out, nil
}

func decodeLiveRows[T any](rows []*LiveRow) ([]StoredDocument[T], error) {
	out := make([]StoredDocument[T], len(rows))
	for i, row := range rows {
		decoded, err := decodeLiveRow[T](row)
		if err != nil {
			return nil, err
		}
		out[i] = decoded
	}
	return out, nil
}

func cloneRecord(m map[string]any) map[string]any {
	if m == nil {
		return nil
	}
	out := make(map[string]any, len(m))
	for k, v := range m {
		out[k] = cloneJSONValue(v)
	}
	return out
}

func cloneJSONValue(v any) any {
	switch x := v.(type) {
	case map[string]any:
		return cloneRecord(x)
	case []any:
		out := make([]any, len(x))
		for i, e := range x {
			out[i] = cloneJSONValue(e)
		}
		return out
	}
	return v
}
