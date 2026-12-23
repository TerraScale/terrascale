package terrascale

import (
	"bytes"
	"encoding/json"
	"errors"
	"math"
	"strconv"
	"time"
	"unicode/utf8"
)

type FilterOp string

const (
	OpEq            FilterOp = "Eq"
	OpNeq           FilterOp = "Neq"
	OpGt            FilterOp = "Gt"
	OpGte           FilterOp = "Gte"
	OpLt            FilterOp = "Lt"
	OpLte           FilterOp = "Lte"
	OpIn            FilterOp = "In"
	OpContains      FilterOp = "Contains"
	OpStartsWith    FilterOp = "StartsWith"
	OpEndsWith      FilterOp = "EndsWith"
	OpIsNull        FilterOp = "IsNull"
	OpAnd           FilterOp = "And"
	OpOr            FilterOp = "Or"
	OpNot           FilterOp = "Not"
	OpRelation      FilterOp = "Relation"
	OpNotIn         FilterOp = "NotIn"
	OpIContains     FilterOp = "IContains"
	OpArrayContains FilterOp = "ArrayContains"
	OpExists        FilterOp = "Exists"
)

type FilterNode struct {
	Op             FilterOp
	Field          string
	Fields         []string
	Value          any
	HasValue       bool
	Children       []FilterNode
	RelationName   string
	RelationFilter *FilterNode
	Args           []Expr
}

func (n FilterNode) MarshalJSON() ([]byte, error) {
	return n.AppendJSON(make([]byte, 0, 64))
}

func (n *FilterNode) AppendJSON(b []byte) ([]byte, error) {
	b = append(b, `{"op":`...)
	b = appendJSONString(b, string(n.Op))
	if n.Field != "" {
		b = append(b, `,"field":`...)
		b = appendJSONString(b, n.Field)
	}
	if n.Fields != nil {
		b = append(b, `,"fields":[`...)
		for i, name := range n.Fields {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendJSONString(b, name)
		}
		b = append(b, ']')
	}
	if n.HasValue || n.Value != nil {
		b = append(b, `,"value":`...)
		var err error
		if b, err = appendJSONValue(b, n.Value); err != nil {
			return nil, err
		}
	}
	if n.Args != nil {
		b = append(b, `,"args":`...)
		var err error
		if b, err = appendExprs(b, n.Args); err != nil {
			return nil, err
		}
	}
	if n.Children != nil {
		b = append(b, `,"children":[`...)
		for i := range n.Children {
			if i > 0 {
				b = append(b, ',')
			}
			var err error
			if b, err = n.Children[i].AppendJSON(b); err != nil {
				return nil, err
			}
		}
		b = append(b, ']')
	}
	if n.RelationName != "" {
		b = append(b, `,"relationName":`...)
		b = appendJSONString(b, n.RelationName)
	}
	if n.RelationFilter != nil {
		b = append(b, `,"relationFilter":`...)
		var err error
		if b, err = n.RelationFilter.AppendJSON(b); err != nil {
			return nil, err
		}
	}
	return append(b, '}'), nil
}

type filterNodeWire struct {
	Op             FilterOp        `json:"op"`
	Field          string          `json:"field"`
	Fields         []string        `json:"fields"`
	Value          json.RawMessage `json:"value"`
	Children       []FilterNode    `json:"children"`
	RelationName   string          `json:"relationName"`
	RelationFilter *FilterNode     `json:"relationFilter"`
	Args           []Expr          `json:"args"`
}

func (n *FilterNode) UnmarshalJSON(data []byte) error {
	var w filterNodeWire
	if err := json.Unmarshal(data, &w); err != nil {
		return err
	}
	*n = FilterNode{Op: w.Op, Field: w.Field, Fields: w.Fields, Children: w.Children, RelationName: w.RelationName, RelationFilter: w.RelationFilter, Args: w.Args}
	if len(w.Value) > 0 {
		n.HasValue = true
		if err := json.Unmarshal(w.Value, &n.Value); err != nil {
			return err
		}
	}
	return nil
}

var errUnsupportedNumber = errors.New("terrascale: NaN and Inf cannot be encoded as JSON")

func appendJSONValue(b []byte, v any) ([]byte, error) {
	switch x := v.(type) {
	case nil:
		return append(b, "null"...), nil
	case string:
		return appendJSONString(b, x), nil
	case bool:
		return strconv.AppendBool(b, x), nil
	case int:
		return strconv.AppendInt(b, int64(x), 10), nil
	case int8:
		return strconv.AppendInt(b, int64(x), 10), nil
	case int16:
		return strconv.AppendInt(b, int64(x), 10), nil
	case int32:
		return strconv.AppendInt(b, int64(x), 10), nil
	case int64:
		return strconv.AppendInt(b, x, 10), nil
	case uint:
		return strconv.AppendUint(b, uint64(x), 10), nil
	case uint8:
		return strconv.AppendUint(b, uint64(x), 10), nil
	case uint16:
		return strconv.AppendUint(b, uint64(x), 10), nil
	case uint32:
		return strconv.AppendUint(b, uint64(x), 10), nil
	case uint64:
		return strconv.AppendUint(b, x, 10), nil
	case float32:
		return appendJSONFloat(b, float64(x), 32)
	case float64:
		return appendJSONFloat(b, x, 64)
	case json.Number:
		if x == "" {
			return append(b, '0'), nil
		}
		if !isValidJSONNumber(string(x)) {
			return nil, errors.New("terrascale: invalid json.Number " + strconv.Quote(string(x)))
		}
		return append(b, x...), nil
	case time.Time:
		return appendJSONString(b, FormatTime(x)), nil
	case *time.Time:
		if x == nil {
			return append(b, "null"...), nil
		}
		return appendJSONString(b, FormatTime(*x)), nil
	case []any:
		b = append(b, '[')
		for i, item := range x {
			if i > 0 {
				b = append(b, ',')
			}
			var err error
			if b, err = appendJSONValue(b, item); err != nil {
				return nil, err
			}
		}
		return append(b, ']'), nil
	case []string:
		b = append(b, '[')
		for i, item := range x {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendJSONString(b, item)
		}
		return append(b, ']'), nil
	case json.RawMessage:
		if len(x) == 0 {
			return append(b, "null"...), nil
		}
		buf := bytes.NewBuffer(b)
		if err := json.Compact(buf, x); err != nil {
			return nil, errors.New("terrascale: invalid json.RawMessage: " + err.Error())
		}
		return buf.Bytes(), nil
	}
	data, err := marshalJSON(v)
	if err != nil {
		return nil, err
	}
	return append(b, data...), nil
}

func appendJSONFloat(b []byte, f float64, bits int) ([]byte, error) {
	if math.IsNaN(f) || math.IsInf(f, 0) {
		return nil, errUnsupportedNumber
	}
	abs := math.Abs(f)
	format := byte('f')
	if abs != 0 {
		if bits == 64 && (abs < 1e-6 || abs >= 1e21) || bits == 32 && (float32(abs) < 1e-6 || float32(abs) >= 1e21) {
			format = 'e'
		}
	}
	b = strconv.AppendFloat(b, f, format, -1, bits)
	if format == 'e' {
		n := len(b)
		if n >= 4 && b[n-4] == 'e' && b[n-3] == '-' && b[n-2] == '0' {
			b[n-2] = b[n-1]
			b = b[:n-1]
		}
	}
	return b, nil
}

const hexDigits = "0123456789abcdef"

func appendJSONString(b []byte, s string) []byte {
	b = append(b, '"')
	start := 0
	for i := 0; i < len(s); {
		c := s[i]
		if c < utf8.RuneSelf {
			if c >= 0x20 && c != '"' && c != '\\' {
				i++
				continue
			}
			b = append(b, s[start:i]...)
			switch c {
			case '"', '\\':
				b = append(b, '\\', c)
			case '\n':
				b = append(b, '\\', 'n')
			case '\r':
				b = append(b, '\\', 'r')
			case '\t':
				b = append(b, '\\', 't')
			default:
				b = append(b, '\\', 'u', '0', '0', hexDigits[c>>4], hexDigits[c&0xf])
			}
			i++
			start = i
			continue
		}
		r, size := utf8.DecodeRuneInString(s[i:])
		if r == utf8.RuneError && size == 1 {
			b = append(b, s[start:i]...)
			b = append(b, `�`...)
			i += size
			start = i
			continue
		}
		if r == ' ' || r == ' ' {
			b = append(b, s[start:i]...)
			b = append(b, '\\', 'u', '2', '0', '2', hexDigits[r&0xf])
			i += size
			start = i
			continue
		}
		i += size
	}
	b = append(b, s[start:]...)
	return append(b, '"')
}

func isValidJSONNumber(s string) bool {
	i := 0
	if i < len(s) && s[i] == '-' {
		i++
	}
	if i >= len(s) {
		return false
	}
	switch {
	case s[i] == '0':
		i++
	case s[i] >= '1' && s[i] <= '9':
		for i < len(s) && s[i] >= '0' && s[i] <= '9' {
			i++
		}
	default:
		return false
	}
	if i < len(s) && s[i] == '.' {
		i++
		if i >= len(s) || s[i] < '0' || s[i] > '9' {
			return false
		}
		for i < len(s) && s[i] >= '0' && s[i] <= '9' {
			i++
		}
	}
	if i < len(s) && (s[i] == 'e' || s[i] == 'E') {
		i++
		if i < len(s) && (s[i] == '+' || s[i] == '-') {
			i++
		}
		if i >= len(s) || s[i] < '0' || s[i] > '9' {
			return false
		}
		for i < len(s) && s[i] >= '0' && s[i] <= '9' {
			i++
		}
	}
	return i == len(s)
}
