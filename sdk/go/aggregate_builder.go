package terrascale

import (
	"context"
	"iter"
	"slices"
	"strconv"
)

const AggregateMaxLimit = 10000

type AggregateExecutor func(ctx context.Context, req AggregateRequest) (*AggregateResponse, error)

func (r *AggregateResponse) PageCursor() (string, bool) {
	return r.NextCursor, true
}

func (c *Collection[T]) AggregateQuery() *AggregateBuilder {
	return NewAggregateBuilder(c.Aggregate)
}

type AggregateBuilder struct {
	exec           AggregateExecutor
	where          *filterLink
	having         *filterLink
	sort           *sortLink
	groupBy        []string
	groups         []AggregateGroup
	metrics        []AggregateMetric
	cursor         string
	limit          int
	hasLimit       bool
	computedGroups bool
	explain        bool
	numbers        AggregateNumbers
}

func NewAggregateBuilder(exec AggregateExecutor) *AggregateBuilder {
	return &AggregateBuilder{exec: exec}
}

func (b *AggregateBuilder) clone() *AggregateBuilder {
	nb := *b
	return &nb
}

func (b *AggregateBuilder) withWhere(op FilterOp, node FilterNode) *AggregateBuilder {
	nb := b.clone()
	l := pushFilterLink(cloneFilterLinkRoot(b.where, op), op, node)
	nb.where = &l
	return nb
}

func (b *AggregateBuilder) Where(node FilterNode) *AggregateBuilder {
	return b.withWhere(OpAnd, node)
}

func (b *AggregateBuilder) WhereEq(field string, value any) *AggregateBuilder {
	return b.withWhere(OpAnd, Eq(field, value))
}

func (b *AggregateBuilder) WhereNeq(field string, value any) *AggregateBuilder {
	return b.withWhere(OpAnd, Neq(field, value))
}

func (b *AggregateBuilder) WhereGt(field string, value any) *AggregateBuilder {
	return b.withWhere(OpAnd, Gt(field, value))
}

func (b *AggregateBuilder) WhereGte(field string, value any) *AggregateBuilder {
	return b.withWhere(OpAnd, Gte(field, value))
}

func (b *AggregateBuilder) WhereLt(field string, value any) *AggregateBuilder {
	return b.withWhere(OpAnd, Lt(field, value))
}

func (b *AggregateBuilder) WhereLte(field string, value any) *AggregateBuilder {
	return b.withWhere(OpAnd, Lte(field, value))
}

func (b *AggregateBuilder) WhereIn(field string, values ...any) *AggregateBuilder {
	return b.withWhere(OpAnd, In(field, values))
}

func (b *AggregateBuilder) WhereNotIn(field string, values ...any) *AggregateBuilder {
	return b.withWhere(OpAnd, NotIn(field, values))
}

func (b *AggregateBuilder) WhereInGroups(fields []string, groups [][]any) *AggregateBuilder {
	return b.withWhere(OpAnd, InGroups(fields, groups))
}

func (b *AggregateBuilder) WhereNotInGroups(fields []string, groups [][]any) *AggregateBuilder {
	return b.withWhere(OpAnd, NotInGroups(fields, groups))
}

func (b *AggregateBuilder) WhereContains(field, value string) *AggregateBuilder {
	return b.withWhere(OpAnd, Contains(field, value))
}

func (b *AggregateBuilder) WhereIContains(field, value string) *AggregateBuilder {
	return b.withWhere(OpAnd, IContains(field, value))
}

func (b *AggregateBuilder) WhereStartsWith(field, value string) *AggregateBuilder {
	return b.withWhere(OpAnd, StartsWith(field, value))
}

func (b *AggregateBuilder) WhereEndsWith(field, value string) *AggregateBuilder {
	return b.withWhere(OpAnd, EndsWith(field, value))
}

func (b *AggregateBuilder) WhereExists(field string, present bool) *AggregateBuilder {
	return b.withWhere(OpAnd, Exists(field, present))
}

func (b *AggregateBuilder) WhereIsNull(field string) *AggregateBuilder {
	return b.withWhere(OpAnd, IsNull(field))
}

func (b *AggregateBuilder) WhereIsEmpty(field string) *AggregateBuilder {
	return b.withWhere(OpAnd, IsEmpty(field))
}

func (b *AggregateBuilder) WhereBetween(field string, low, high any) *AggregateBuilder {
	return b.withWhere(OpAnd, Between(field, low, high))
}

func (b *AggregateBuilder) WhereRelation(name string, where *FilterNode) *AggregateBuilder {
	return b.withWhere(OpAnd, Relation(name, where))
}

func (b *AggregateBuilder) And(node FilterNode) *AggregateBuilder {
	return b.withWhere(OpAnd, node)
}

func (b *AggregateBuilder) Or(node FilterNode) *AggregateBuilder {
	return b.withWhere(OpOr, node)
}

func (b *AggregateBuilder) Not(node FilterNode) *AggregateBuilder {
	return b.withWhere(OpAnd, Not(node))
}

func (b *AggregateBuilder) GroupBy(fields ...string) *AggregateBuilder {
	if len(fields) == 0 {
		return b.clone()
	}
	nb := b.clone()
	groupBy := make([]string, len(b.groupBy)+len(fields))
	copy(groupBy, b.groupBy)
	copy(groupBy[len(b.groupBy):], fields)
	nb.groupBy = groupBy

	groups := make([]AggregateGroup, len(b.groups)+len(fields))
	copy(groups, b.groups)
	for i, field := range fields {
		groups[len(b.groups)+i] = GroupField(field)
	}
	nb.groups = groups
	return nb
}

func (b *AggregateBuilder) GroupByExpr(as string, expr Expr) *AggregateBuilder {
	nb := b.clone()
	nb.groups = appendOne(b.groups, GroupExpr(as, expr))
	nb.computedGroups = true
	return nb
}

func (b *AggregateBuilder) Count(as string) *AggregateBuilder {
	return b.Metric(Metric(as, AggCount, ""))
}

func (b *AggregateBuilder) CountField(as, field string) *AggregateBuilder {
	return b.Metric(Metric(as, AggCount, field))
}

func (b *AggregateBuilder) CountExpr(as string, expr Expr) *AggregateBuilder {
	return b.Metric(MetricExpr(as, AggCount, expr))
}

func (b *AggregateBuilder) Sum(as, field string) *AggregateBuilder {
	return b.Metric(Metric(as, AggSum, field))
}

func (b *AggregateBuilder) SumExpr(as string, expr Expr) *AggregateBuilder {
	return b.Metric(MetricExpr(as, AggSum, expr))
}

func (b *AggregateBuilder) Avg(as, field string) *AggregateBuilder {
	return b.Metric(Metric(as, AggAvg, field))
}

func (b *AggregateBuilder) AvgExpr(as string, expr Expr) *AggregateBuilder {
	return b.Metric(MetricExpr(as, AggAvg, expr))
}

func (b *AggregateBuilder) Min(as, field string) *AggregateBuilder {
	return b.Metric(Metric(as, AggMin, field))
}

func (b *AggregateBuilder) MinExpr(as string, expr Expr) *AggregateBuilder {
	return b.Metric(MetricExpr(as, AggMin, expr))
}

func (b *AggregateBuilder) Max(as, field string) *AggregateBuilder {
	return b.Metric(Metric(as, AggMax, field))
}

func (b *AggregateBuilder) MaxExpr(as string, expr Expr) *AggregateBuilder {
	return b.Metric(MetricExpr(as, AggMax, expr))
}

func (b *AggregateBuilder) Metric(metric AggregateMetric) *AggregateBuilder {
	nb := b.clone()
	m := Metric(metric.As, metric.Function, metric.Field)
	m.Expr = cloneExprPtr(metric.Expr)
	nb.metrics = appendOne(b.metrics, m)
	return nb
}

func (b *AggregateBuilder) Having(node FilterNode) *AggregateBuilder {
	nb := b.clone()
	l := pushFilterLink(cloneFilterLinkRoot(b.having, OpAnd), OpAnd, node)
	nb.having = &l
	return nb
}

func (b *AggregateBuilder) Sort(field string, dir SortDirection) *AggregateBuilder {
	nb := b.clone()
	l := pushSortLink(b.sort, SortSpec{Field: field, Direction: normalizeSortDirection(dir)})
	nb.sort = &l
	return nb
}

func (b *AggregateBuilder) SortAsc(field string) *AggregateBuilder {
	return b.Sort(field, Asc)
}

func (b *AggregateBuilder) SortDesc(field string) *AggregateBuilder {
	return b.Sort(field, Desc)
}

func (b *AggregateBuilder) Limit(n int) *AggregateBuilder {
	nb := b.clone()
	nb.limit = n
	nb.hasLimit = true
	return nb
}

func (b *AggregateBuilder) Cursor(c string) *AggregateBuilder {
	nb := b.clone()
	nb.cursor = c
	return nb
}

func (b *AggregateBuilder) Explain() *AggregateBuilder {
	nb := b.clone()
	nb.explain = true
	return nb
}

func (b *AggregateBuilder) WholeNumbersAsText() *AggregateBuilder {
	nb := b.clone()
	nb.numbers = AggregateNumbersText
	return nb
}

func cloneAggregateGroups(in []AggregateGroup) []AggregateGroup {
	if len(in) == 0 {
		return nil
	}
	out := make([]AggregateGroup, len(in))
	for i := range in {
		out[i] = AggregateGroup{
			Field: in[i].Field,
			As:    in[i].As,
			Expr:  cloneExprPtr(in[i].Expr),
		}
	}
	return out
}

func (b *AggregateBuilder) ToRequest() AggregateRequest {
	req := AggregateRequest{
		Where:   b.where.materialize(),
		Explain: b.explain,
		Numbers: b.numbers,
		Having:  b.having.materialize(),
		Sort:    b.sort.slice(),
		Cursor:  b.cursor,
	}
	if b.computedGroups {
		req.Groups = cloneAggregateGroups(b.groups)
	} else if len(b.groupBy) > 0 {
		req.GroupBy = slices.Clone(b.groupBy)
	}
	if len(b.metrics) > 0 {
		req.Metrics = make([]AggregateMetric, len(b.metrics))
		for i := range b.metrics {
			m := b.metrics[i]
			m.Expr = cloneExprPtr(m.Expr)
			req.Metrics[i] = m
		}
	}
	if b.hasLimit {
		req.Limit = Int(b.limit)
	}
	return req
}

func (b *AggregateBuilder) validate() error {
	if b.hasLimit && (b.limit < 1 || b.limit > AggregateMaxLimit) {
		return validationError("limit must be an integer between 1 and " + strconv.Itoa(AggregateMaxLimit) + ".")
	}
	if b.computedGroups {
		for i := range b.groups {
			g := &b.groups[i]
			if g.Expr != nil {
				if trimJSSpace(g.As) == "" {
					return validationError("group expression alias must not be blank.")
				}
				if err := g.Expr.Validate(); err != nil {
					return err
				}
			} else if trimJSSpace(g.Field) == "" {
				return validationError("group field must not be blank.")
			}
		}
	} else {
		for _, field := range b.groupBy {
			if trimJSSpace(field) == "" {
				return validationError("group field must not be blank.")
			}
		}
	}
	for i := range b.metrics {
		m := &b.metrics[i]
		if trimJSSpace(m.As) == "" {
			return validationError("metric alias must not be blank.")
		}
		if m.Expr != nil {
			if err := m.Expr.Validate(); err != nil {
				return err
			}
		}
	}
	return nil
}

func (b *AggregateBuilder) Run(ctx context.Context) (*AggregateResponse, error) {
	if b.exec == nil {
		return nil, invalidRequestError("Aggregate builder has no executor.", nil)
	}
	if err := b.validate(); err != nil {
		return nil, err
	}
	return b.exec(ctx, b.ToRequest())
}

func (b *AggregateBuilder) runPage(ctx context.Context) (*AggregateResponse, error) {
	resp, err := b.Run(ctx)
	if err == nil && resp == nil {
		resp = &AggregateResponse{}
	}
	return resp, err
}

func (b *AggregateBuilder) StreamPages(ctx context.Context) iter.Seq2[*AggregateResponse, error] {
	if ctx == nil {
		ctx = context.Background()
	}
	return func(yield func(*AggregateResponse, error) bool) {
		first := true
		fetch := func(ctx context.Context, cursor string) (*AggregateResponse, error) {
			if first {
				first = false
				return b.runPage(ctx)
			}
			nb := b.clone()
			nb.cursor = cursor
			return nb.runPage(ctx)
		}
		for page, err := range StreamCursorPages(ctx, b.cursor, fetch) {
			if !yield(page, err) {
				return
			}
		}
	}
}

func (b *AggregateBuilder) StreamRows(ctx context.Context) iter.Seq2[map[string]any, error] {
	if ctx == nil {
		ctx = context.Background()
	}
	return func(yield func(map[string]any, error) bool) {
		for page, err := range b.StreamPages(ctx) {
			if err != nil {
				yield(nil, err)
				return
			}
			for _, row := range page.Rows {
				if err := ctx.Err(); err != nil {
					yield(nil, contextError(ctx, err))
					return
				}
				if !yield(row, nil) {
					return
				}
			}
		}
	}
}
