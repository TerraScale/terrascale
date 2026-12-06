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

func applyAt(container any, path []string, index int, op *LiveWireFieldOp) (any, bool, bool) {
	m, ok := container.(map[string]any)
	if !ok {
		return nil, false, false
	}
	key := path[index]
	current, present := m[key]
	if index == len(path)-1 {
		if op.Op == LiveFieldUnset {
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
		if op.Op == LiveFieldUnset {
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

func ApplyFieldOps(row *LiveRow, ops []LiveWireFieldOp) (*LiveRow, bool) {
	if row == nil {
		return nil, false
	}
	current := row
	copied := false
	writable := func() {
		if !copied {
			clone := *current
			current = &clone
			copied = true
		}
	}
	for i := range ops {
		op := &ops[i]
		if (op.Op != LiveFieldSet && op.Op != LiveFieldUnset) || len(op.Path) == 0 || !isLiveRootField(op.Path[0]) {
			return nil, false
		}
		if op.Path[0] == "data" {
			if len(op.Path) == 1 {
				data, ok := op.Value.(map[string]any)
				if op.Op == LiveFieldUnset || !ok {
					return nil, false
				}
				writable()
				current.Data = data
				continue
			}
			next, changed, ok := applyAt(map[string]any(current.Data), op.Path, 1, op)
			if !ok {
				return nil, false
			}
			if changed {
				writable()
				current.Data = next.(map[string]any)
			}
			continue
		}
		if len(op.Path) != 1 {
			return nil, false
		}
		value := ""
		if op.Op == LiveFieldSet {
			s, ok := op.Value.(string)
			if !ok {
				return nil, false
			}
			value = s
		}
		field := &current.CreatedAt
		if op.Path[0] == "updatedAt" {
			field = &current.UpdatedAt
		}
		if *field != value {
			writable()
			if op.Path[0] == "updatedAt" {
				current.UpdatedAt = value
			} else {
				current.CreatedAt = value
			}
		}
	}
	return current, true
}
