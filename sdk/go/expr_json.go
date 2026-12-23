package terrascale

import (
	"encoding/json"
	"strings"
)

func (e Expr) MarshalJSON() ([]byte, error) {
	return e.AppendJSON(make([]byte, 0, 48))
}

func (e *Expr) AppendJSON(b []byte) ([]byte, error) {
	var err error
	switch {
	case e.Cond != nil:
		return e.Cond.AppendJSON(b)
	case e.Op != "":
		b = append(b, `{"op":`...)
		b = appendJSONString(b, string(e.Op))
		b = append(b, `,"args":`...)
		if b, err = appendExprs(b, e.Args); err != nil {
			return nil, err
		}
		return append(b, '}'), nil
	case e.HasValue || e.Value != nil:
		b = append(b, `{"value":`...)
		if b, err = appendJSONValue(b, e.Value); err != nil {
			return nil, err
		}
		if e.Type != "" {
			b = append(b, `,"type":`...)
			b = appendJSONString(b, string(e.Type))
		}
		return append(b, '}'), nil
	}
	b = append(b, `{"field":`...)
	b = appendJSONString(b, e.Field)
	return append(b, '}'), nil
}

func appendExprs(b []byte, args []Expr) ([]byte, error) {
	b = append(b, '[')
	for i := range args {
		if i > 0 {
			b = append(b, ',')
		}
		var err error
		if b, err = args[i].AppendJSON(b); err != nil {
			return nil, err
		}
	}
	return append(b, ']'), nil
}

type exprWire struct {
	Op    string          `json:"op"`
	Args  []Expr          `json:"args"`
	Field string          `json:"field"`
	Value json.RawMessage `json:"value"`
	Type  FieldType       `json:"type"`
}

var filterOpNames = []FilterOp{
	OpEq, OpNeq, OpGt, OpGte, OpLt, OpLte, OpIn, OpNotIn, OpContains, OpIContains, OpStartsWith, OpEndsWith,
	OpIsNull, OpAnd, OpOr, OpNot, OpRelation, OpArrayContains, OpExists, OpBetween, OpIsEmpty,
}

func isFilterOpName(op string) bool {
	for _, name := range filterOpNames {
		if strings.EqualFold(op, string(name)) {
			return true
		}
	}
	return false
}

func (e *Expr) UnmarshalJSON(data []byte) error {
	var w exprWire
	if err := json.Unmarshal(data, &w); err != nil {
		return err
	}
	if w.Op != "" {
		if isFilterOpName(w.Op) {
			var n FilterNode
			if err := json.Unmarshal(data, &n); err != nil {
				return err
			}
			*e = Expr{Cond: &n}
			return nil
		}
		if w.Args == nil {
			w.Args = []Expr{}
		}
		*e = Expr{Op: ExprOp(w.Op), Args: w.Args}
		return nil
	}
	*e = Expr{Field: w.Field, Type: w.Type}
	if len(w.Value) > 0 {
		e.HasValue = true
		if err := json.Unmarshal(w.Value, &e.Value); err != nil {
			return err
		}
	}
	return nil
}

func filterHasArgs(n *FilterNode) bool {
	if n == nil {
		return false
	}
	if n.Args != nil {
		return true
	}
	for i := range n.Children {
		if filterHasArgs(&n.Children[i]) {
			return true
		}
	}
	return filterHasArgs(n.RelationFilter)
}

type sortSpecPlain SortSpec

func (s SortSpec) MarshalJSON() ([]byte, error) {
	if s.Expr == nil {
		return marshalJSON(sortSpecPlain(s))
	}
	return appendSortSpec(make([]byte, 0, 64), &s)
}

func appendSortSpec(b []byte, s *SortSpec) ([]byte, error) {
	if s.Expr != nil {
		b = append(b, `{"expr":`...)
		var err error
		if b, err = s.Expr.AppendJSON(b); err != nil {
			return nil, err
		}
	} else {
		b = append(b, `{"field":`...)
		b = appendJSONString(b, s.Field)
	}
	if s.Direction != "" {
		b = append(b, `,"direction":`...)
		b = appendJSONString(b, string(s.Direction))
	}
	return append(b, '}'), nil
}

type SelectExpr struct {
	As   string `json:"as"`
	Expr Expr   `json:"expr"`
}

func Computed(as string, expr Expr) SelectExpr {
	return SelectExpr{As: as, Expr: cloneExpr(&expr)}
}

func (s *SelectExpr) AppendJSON(b []byte) ([]byte, error) {
	b = append(b, `{"as":`...)
	b = appendJSONString(b, s.As)
	b = append(b, `,"expr":`...)
	var err error
	if b, err = s.Expr.AppendJSON(b); err != nil {
		return nil, err
	}
	return append(b, '}'), nil
}

func appendSelect(b []byte, fields []string, computed []SelectExpr) ([]byte, error) {
	b = append(b, '[')
	for i, f := range fields {
		if i > 0 {
			b = append(b, ',')
		}
		b = appendJSONString(b, f)
	}
	for i := range computed {
		if i > 0 || len(fields) > 0 {
			b = append(b, ',')
		}
		var err error
		if b, err = computed[i].AppendJSON(b); err != nil {
			return nil, err
		}
	}
	return append(b, ']'), nil
}

func cloneSelectExprs(in []SelectExpr) []SelectExpr {
	if in == nil {
		return nil
	}
	out := make([]SelectExpr, len(in))
	for i := range in {
		out[i] = SelectExpr{As: in[i].As, Expr: cloneExpr(&in[i].Expr)}
	}
	return out
}

type queryRequestPlain QueryRequest

type queryRequestWire struct {
	queryRequestPlain
	Select json.RawMessage `json:"select,omitempty"`
}

func (r QueryRequest) MarshalJSON() ([]byte, error) {
	if len(r.SelectExprs) == 0 {
		return marshalJSON(queryRequestPlain(r))
	}
	sel, err := appendSelect(make([]byte, 0, 96), r.Select, r.SelectExprs)
	if err != nil {
		return nil, err
	}
	return marshalJSON(queryRequestWire{queryRequestPlain: queryRequestPlain(r), Select: sel})
}

type AggregateGroup struct {
	Field string
	As    string
	Expr  *Expr
}

func GroupField(name string) AggregateGroup {
	return AggregateGroup{Field: name}
}

func GroupExpr(as string, expr Expr) AggregateGroup {
	e := cloneExpr(&expr)
	return AggregateGroup{As: as, Expr: &e}
}

func (g AggregateGroup) MarshalJSON() ([]byte, error) {
	if g.Expr == nil {
		return appendJSONString(make([]byte, 0, len(g.Field)+2), g.Field), nil
	}
	b := append(make([]byte, 0, 64), `{"as":`...)
	b = appendJSONString(b, g.As)
	b = append(b, `,"expr":`...)
	b, err := g.Expr.AppendJSON(b)
	if err != nil {
		return nil, err
	}
	return append(b, '}'), nil
}

func MetricExpr(as string, fn AggregateFunction, expr Expr) AggregateMetric {
	m := Metric(as, fn, "")
	e := cloneExpr(&expr)
	m.Expr = &e
	return m
}

type aggregateRequestPlain AggregateRequest

type aggregateRequestWire struct {
	aggregateRequestPlain
	GroupBy []any `json:"groupBy,omitempty"`
}

func (r AggregateRequest) MarshalJSON() ([]byte, error) {
	if len(r.Groups) == 0 {
		return marshalJSON(aggregateRequestPlain(r))
	}
	groups := make([]any, 0, len(r.GroupBy)+len(r.Groups))
	for _, name := range r.GroupBy {
		groups = append(groups, name)
	}
	for _, g := range r.Groups {
		groups = append(groups, g)
	}
	return marshalJSON(aggregateRequestWire{aggregateRequestPlain: aggregateRequestPlain(r), GroupBy: groups})
}
