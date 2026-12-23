package terrascale

import (
	"reflect"
	"slices"
	"strconv"
	"strings"
	"time"
)

func toFilterValue(v any) any {
	switch x := v.(type) {
	case nil:
		return nil
	case string, bool, int, int64, float64:
		return v
	case time.Time:
		return FormatTime(x)
	case *time.Time:
		if x == nil {
			return nil
		}
		return FormatTime(*x)
	case []any:
		out := make([]any, len(x))
		for i, item := range x {
			out[i] = toFilterValue(item)
		}
		return out
	case []time.Time:
		out := make([]any, len(x))
		for i, item := range x {
			out[i] = FormatTime(item)
		}
		return out
	case map[string]any:
		out := make(map[string]any, len(x))
		for k, item := range x {
			out[k] = toFilterValue(item)
		}
		return out
	}
	return v
}

func compareNode(op FilterOp, field string, value any) FilterNode {
	return FilterNode{Op: op, Field: field, Value: toFilterValue(value), HasValue: true}
}

func listNode(op FilterOp, field string, values []any) FilterNode {
	out := make([]any, len(values))
	for i, item := range values {
		out[i] = toFilterValue(item)
	}
	return FilterNode{Op: op, Field: field, Value: out, HasValue: true}
}

func listNodeOf[T any](op FilterOp, field string, values []T) FilterNode {
	out := make([]any, len(values))
	for i := range values {
		out[i] = toFilterValue(any(values[i]))
	}
	return FilterNode{Op: op, Field: field, Value: out, HasValue: true}
}

func Eq(field string, value any) FilterNode {
	return compareNode(OpEq, field, value)
}

func Neq(field string, value any) FilterNode {
	return compareNode(OpNeq, field, value)
}

func Gt(field string, value any) FilterNode {
	return compareNode(OpGt, field, value)
}

func Gte(field string, value any) FilterNode {
	return compareNode(OpGte, field, value)
}

func Lt(field string, value any) FilterNode {
	return compareNode(OpLt, field, value)
}

func Lte(field string, value any) FilterNode {
	return compareNode(OpLte, field, value)
}

func In(field string, values []any) FilterNode {
	return listNode(OpIn, field, values)
}

func NotIn(field string, values []any) FilterNode {
	return listNode(OpNotIn, field, values)
}

func InGroups(fields []string, groups [][]any) FilterNode {
	return groupsNode(OpIn, fields, groups)
}

func NotInGroups(fields []string, groups [][]any) FilterNode {
	return groupsNode(OpNotIn, fields, groups)
}

func groupsNode(op FilterOp, fields []string, groups [][]any) FilterNode {
	values := make([]any, len(groups))
	for i, group := range groups {
		values[i] = append([]any(nil), group...)
	}
	return FilterNode{Op: op, Fields: append([]string(nil), fields...), Value: values, HasValue: true}
}

func InOf[T any](field string, values []T) FilterNode {
	return listNodeOf(OpIn, field, values)
}

func NotInOf[T any](field string, values []T) FilterNode {
	return listNodeOf(OpNotIn, field, values)
}

func Contains(field, value string) FilterNode {
	return FilterNode{Op: OpContains, Field: field, Value: value, HasValue: true}
}

func IContains(field, value string) FilterNode {
	return FilterNode{Op: OpIContains, Field: field, Value: value, HasValue: true}
}

func StartsWith(field, value string) FilterNode {
	return FilterNode{Op: OpStartsWith, Field: field, Value: value, HasValue: true}
}

func EndsWith(field, value string) FilterNode {
	return FilterNode{Op: OpEndsWith, Field: field, Value: value, HasValue: true}
}

func ArrayContains(field string, value any) FilterNode {
	return compareNode(OpArrayContains, field, value)
}

func Exists(field string, present bool) FilterNode {
	return FilterNode{Op: OpExists, Field: field, Value: present, HasValue: true}
}

func IsNull(field string) FilterNode {
	return FilterNode{Op: OpIsNull, Field: field}
}

func IsNotNull(field string) FilterNode {
	return FilterNode{Op: OpIsNull, Field: field, Value: false, HasValue: true}
}

func And(nodes ...FilterNode) FilterNode {
	children := make([]FilterNode, len(nodes))
	copy(children, nodes)
	return FilterNode{Op: OpAnd, Children: children}
}

func Or(nodes ...FilterNode) FilterNode {
	children := make([]FilterNode, len(nodes))
	copy(children, nodes)
	return FilterNode{Op: OpOr, Children: children}
}

func Not(node FilterNode) FilterNode {
	return FilterNode{Op: OpNot, Children: []FilterNode{node}}
}

func Relation(name string, where *FilterNode) FilterNode {
	if where == nil {
		return FilterNode{Op: OpRelation, RelationName: name}
	}
	inner := *where
	return FilterNode{Op: OpRelation, RelationName: name, RelationFilter: &inner}
}

func cloneFilterValue(v any) any {
	switch x := v.(type) {
	case []any:
		out := make([]any, len(x))
		for i, item := range x {
			out[i] = cloneFilterValue(item)
		}
		return out
	case map[string]any:
		out := make(map[string]any, len(x))
		for k, item := range x {
			out[k] = cloneFilterValue(item)
		}
		return out
	}
	return v
}

func cloneFilter(n *FilterNode) FilterNode {
	out := *n
	out.Value = cloneFilterValue(n.Value)
	if n.Children != nil {
		out.Children = make([]FilterNode, len(n.Children))
		for i := range n.Children {
			out.Children[i] = cloneFilter(&n.Children[i])
		}
	}
	if n.RelationFilter != nil {
		inner := cloneFilter(n.RelationFilter)
		out.RelationFilter = &inner
	}
	out.Args = cloneExprs(n.Args)
	return out
}

func cloneFilterPtr(n *FilterNode) *FilterNode {
	if n == nil {
		return nil
	}
	out := cloneFilter(n)
	return &out
}

func isArrayValue(v any) bool {
	switch v.(type) {
	case nil, string, bool, int, int64, float64, map[string]any, time.Time, []byte:
		return false
	case []any, []string, []int, []int64, []float64, []bool, []time.Time, []map[string]any:
		return true
	}
	rv := reflect.ValueOf(v)
	switch rv.Kind() {
	case reflect.Slice:
		return rv.Type().Elem().Kind() != reflect.Uint8
	case reflect.Array:
		return true
	}
	return false
}

func arrayItems(v any) []any {
	switch x := v.(type) {
	case []any:
		return x
	case []string:
		out := make([]any, len(x))
		for i, item := range x {
			out[i] = item
		}
		return out
	case []map[string]any:
		out := make([]any, len(x))
		for i, item := range x {
			out[i] = item
		}
		return out
	case []FilterNode:
		out := make([]any, len(x))
		for i := range x {
			out[i] = x[i]
		}
		return out
	}
	rv := reflect.ValueOf(v)
	out := make([]any, rv.Len())
	for i := range out {
		out[i] = rv.Index(i).Interface()
	}
	return out
}

func asObject(v any) (map[string]any, bool) {
	switch x := v.(type) {
	case map[string]any:
		return x, x != nil
	case nil, string, bool, int, int64, float64, time.Time, FilterNode, *FilterNode:
		return nil, false
	}
	rv := reflect.ValueOf(v)
	if rv.Kind() != reflect.Map || rv.Type().Key().Kind() != reflect.String || rv.IsNil() {
		return nil, false
	}
	out := make(map[string]any, rv.Len())
	iter := rv.MapRange()
	for iter.Next() {
		out[iter.Key().String()] = iter.Value().Interface()
	}
	return out, true
}

func isNodeLike(v any) bool {
	switch x := v.(type) {
	case FilterNode:
		return true
	case *FilterNode:
		return x != nil
	}
	_, ok := asObject(v)
	return ok
}

type shorthandOp struct {
	op   FilterOp
	kind byte
}

const (
	shorthandCompare byte = iota
	shorthandList
	shorthandIsNull
	shorthandExists
)

var shorthandOperators = map[string]shorthandOp{
	"eq":            {OpEq, shorthandCompare},
	"neq":           {OpNeq, shorthandCompare},
	"gt":            {OpGt, shorthandCompare},
	"gte":           {OpGte, shorthandCompare},
	"lt":            {OpLt, shorthandCompare},
	"lte":           {OpLte, shorthandCompare},
	"in":            {OpIn, shorthandList},
	"notin":         {OpNotIn, shorthandList},
	"contains":      {OpContains, shorthandCompare},
	"icontains":     {OpIContains, shorthandCompare},
	"startswith":    {OpStartsWith, shorthandCompare},
	"endswith":      {OpEndsWith, shorthandCompare},
	"arraycontains": {OpArrayContains, shorthandCompare},
	"isnull":        {OpIsNull, shorthandIsNull},
	"exists":        {OpExists, shorthandExists},
}

func FilterFromMap(m map[string]any) (FilterNode, error) {
	if m == nil {
		return FilterNode{Op: OpAnd, Children: []FilterNode{}}, nil
	}
	return compileMap(m)
}

func filterShapeError(key, problem string) error {
	return validationError("Filter key " + strconv.Quote(key) + " " + problem + ".")
}

func sortedKeys(m map[string]any) []string {
	keys := make([]string, 0, len(m))
	for k := range m {
		keys = append(keys, k)
	}
	slices.Sort(keys)
	return keys
}

func compileNodeValue(v any) (FilterNode, error) {
	switch x := v.(type) {
	case FilterNode:
		return x, nil
	case *FilterNode:
		if x != nil {
			return *x, nil
		}
	}
	if m, ok := asObject(v); ok {
		return compileMap(m)
	}
	return FilterNode{}, validationError("Filter must be a JSON object.")
}

func compileMap(m map[string]any) (FilterNode, error) {
	if isCanonicalMap(m) {
		return canonicalFromMap(m)
	}
	if len(m) == 1 {
		for k, v := range m {
			return compileEntry(k, v)
		}
	}
	children := make([]FilterNode, 0, len(m))
	for _, k := range sortedKeys(m) {
		node, err := compileEntry(k, m[k])
		if err != nil {
			return FilterNode{}, err
		}
		children = append(children, node)
	}
	return FilterNode{Op: OpAnd, Children: children}, nil
}

func compileEntry(key string, value any) (FilterNode, error) {
	if strings.HasPrefix(key, "$") {
		return compileLogical(key, value)
	}
	if trimJSSpace(key) == "" {
		return FilterNode{}, filterShapeError(key, "must not be blank")
	}
	switch value.(type) {
	case FilterNode, *FilterNode:
		return FilterNode{}, filterShapeError(key, "must map to a value or an operator object")
	}
	if isArrayValue(value) {
		return FilterNode{}, filterShapeError(key, "must not map to an array; use an \"in\" operator")
	}
	if ops, ok := asObject(value); ok {
		if len(ops) == 0 {
			return FilterNode{}, filterShapeError(key, "has an empty operator object")
		}
		if len(ops) == 1 {
			for op, operand := range ops {
				return compileOperator(key, op, operand)
			}
		}
		children := make([]FilterNode, 0, len(ops))
		for _, op := range sortedKeys(ops) {
			node, err := compileOperator(key, op, ops[op])
			if err != nil {
				return FilterNode{}, err
			}
			children = append(children, node)
		}
		return FilterNode{Op: OpAnd, Children: children}, nil
	}
	return compareNode(OpEq, key, value), nil
}

func compileLogical(key string, value any) (FilterNode, error) {
	switch strings.ToLower(key) {
	case "$and", "$or":
		op := OpAnd
		if strings.EqualFold(key, "$or") {
			op = OpOr
		}
		if value == nil || !isArrayValue(value) {
			return FilterNode{}, filterShapeError(key, "must map to an array of filter objects")
		}
		items := arrayItems(value)
		for _, item := range items {
			if !isNodeLike(item) {
				return FilterNode{}, filterShapeError(key, "must map to an array of filter objects")
			}
		}
		children := make([]FilterNode, len(items))
		for i, item := range items {
			node, err := compileNodeValue(item)
			if err != nil {
				return FilterNode{}, err
			}
			children[i] = node
		}
		return FilterNode{Op: op, Children: children}, nil
	case "$not":
		if !isNodeLike(value) {
			return FilterNode{}, filterShapeError(key, "must map to a filter object")
		}
		node, err := compileNodeValue(value)
		if err != nil {
			return FilterNode{}, err
		}
		return FilterNode{Op: OpNot, Children: []FilterNode{node}}, nil
	case "$relation":
		return compileRelationClause(key, value)
	}
	return FilterNode{}, filterShapeError(key, "is not a supported logical operator")
}

func compileRelationClause(key string, value any) (FilterNode, error) {
	clause, ok := asObject(value)
	if !ok {
		return FilterNode{}, filterShapeError(key, "must map to an object with a relation name")
	}
	name, ok := clause["name"].(string)
	if !ok || trimJSSpace(name) == "" {
		return FilterNode{}, filterShapeError(key, "must map to an object with a relation name")
	}
	where := clause["where"]
	if where == nil {
		return FilterNode{Op: OpRelation, RelationName: name}, nil
	}
	if !isNodeLike(where) {
		return FilterNode{}, filterShapeError(key, "has a relation where clause that is not a filter object")
	}
	inner, err := compileNodeValue(where)
	if err != nil {
		return FilterNode{}, err
	}
	return FilterNode{Op: OpRelation, RelationName: name, RelationFilter: &inner}, nil
}

func compileOperator(field, key string, value any) (FilterNode, error) {
	name := strings.ToLower(strings.TrimPrefix(key, "$"))
	if name == "relation" {
		if value == nil || value == true {
			return FilterNode{Op: OpRelation, RelationName: field}, nil
		}
		if isNodeLike(value) {
			inner, err := compileNodeValue(value)
			if err != nil {
				return FilterNode{}, err
			}
			return FilterNode{Op: OpRelation, RelationName: field, RelationFilter: &inner}, nil
		}
		return FilterNode{}, filterShapeError(field, "has a relation operator that is not true, null or a filter object")
	}
	spec, ok := shorthandOperators[name]
	if !ok {
		return FilterNode{}, filterShapeError(field, "uses unsupported operator "+strconv.Quote(key))
	}
	switch spec.kind {
	case shorthandList:
		if isArrayValue(value) {
			return listNode(spec.op, field, arrayItems(value)), nil
		}
		return FilterNode{Op: spec.op, Field: field, Value: []any{toFilterValue(value)}, HasValue: true}, nil
	case shorthandIsNull:
		if b, isBool := value.(bool); isBool && !b {
			return IsNotNull(field), nil
		}
		return IsNull(field), nil
	case shorthandExists:
		b, isBool := value.(bool)
		return Exists(field, !isBool || b), nil
	}
	return compareNode(spec.op, field, value), nil
}

func canonicalKey(k string) string {
	switch len(k) {
	case 2:
		if strings.EqualFold(k, "op") {
			return "op"
		}
	case 5:
		if strings.EqualFold(k, "field") {
			return "field"
		}
		if strings.EqualFold(k, "value") {
			return "value"
		}
	case 6:
		if strings.EqualFold(k, "fields") {
			return "fields"
		}
	case 8:
		if strings.EqualFold(k, "children") {
			return "children"
		}
	case 12:
		if strings.EqualFold(k, "relationname") {
			return "relationName"
		}
	case 14:
		if strings.EqualFold(k, "relationfilter") {
			return "relationFilter"
		}
	}
	return ""
}

func isCanonicalMap(m map[string]any) bool {
	hasOp := false
	for k := range m {
		c := canonicalKey(k)
		if c == "" {
			return false
		}
		if c == "op" {
			hasOp = true
		}
	}
	return hasOp
}

func canonicalNode(v any) (FilterNode, error) {
	switch x := v.(type) {
	case FilterNode:
		return x, nil
	case *FilterNode:
		if x != nil {
			return *x, nil
		}
	}
	if m, ok := asObject(v); ok && isCanonicalMap(m) {
		return canonicalFromMap(m)
	}
	return FilterNode{}, validationError("Filter children and relation filters must be canonical filter nodes.")
}

func canonicalFromMap(m map[string]any) (FilterNode, error) {
	var n FilterNode
	for k, v := range m {
		switch canonicalKey(k) {
		case "op":
			switch op := v.(type) {
			case string:
				n.Op = FilterOp(op)
			case FilterOp:
				n.Op = op
			default:
				return FilterNode{}, filterShapeError(k, "must be a string")
			}
		case "field":
			if v == nil {
				continue
			}
			s, ok := v.(string)
			if !ok {
				return FilterNode{}, filterShapeError(k, "must be a string")
			}
			n.Field = s
		case "fields":
			if v == nil {
				continue
			}
			if !isArrayValue(v) {
				return FilterNode{}, filterShapeError(k, "must be an array of strings")
			}
			items := arrayItems(v)
			n.Fields = make([]string, len(items))
			for i, item := range items {
				s, ok := item.(string)
				if !ok {
					return FilterNode{}, filterShapeError(k, "must be an array of strings")
				}
				n.Fields[i] = s
			}
		case "value":
			n.Value = toFilterValue(v)
			n.HasValue = true
		case "relationName":
			if v == nil {
				continue
			}
			s, ok := v.(string)
			if !ok {
				return FilterNode{}, filterShapeError(k, "must be a string")
			}
			n.RelationName = s
		case "children":
			if v == nil {
				continue
			}
			if !isArrayValue(v) {
				return FilterNode{}, filterShapeError(k, "must be an array of filter nodes")
			}
			items := arrayItems(v)
			n.Children = make([]FilterNode, len(items))
			for i, item := range items {
				child, err := canonicalNode(item)
				if err != nil {
					return FilterNode{}, err
				}
				n.Children[i] = child
			}
		case "relationFilter":
			if v == nil {
				continue
			}
			inner, err := canonicalNode(v)
			if err != nil {
				return FilterNode{}, err
			}
			n.RelationFilter = &inner
		}
	}
	return n, nil
}

func trimJSSpace(s string) string {
	return strings.TrimFunc(s, isJSSpace)
}

func isJSSpace(r rune) bool {
	if r < 0x80 {
		return r == ' ' || r >= '\t' && r <= '\r'
	}
	return isUnicodeSpace(r)
}
