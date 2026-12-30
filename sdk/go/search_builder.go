package terrascale

import (
	"context"
	"slices"
)

type SearchExecutor[T any] func(ctx context.Context, query string, opts *SearchOptions) (*QueryResponse[T], error)

func (c *Collection[T]) SearchQuery(query string) *SearchBuilder[T] {
	return NewSearchBuilder(query, c.Search)
}

type SearchBuilder[T any] struct {
	exec     SearchExecutor[T]
	query    string
	where    *filterLink
	include  []IncludeSpec
	sel      []string
	limit    int
	offset   int
	hasLimit bool
	hasOff   bool
	hasTotal bool
	total    bool
	match    SearchMatch
	langs    []SearchLanguage
	scores   bool
	vector   *SearchVector
}

func NewSearchBuilder[T any](query string, exec SearchExecutor[T]) *SearchBuilder[T] {
	return &SearchBuilder[T]{query: query, exec: exec}
}

func (b *SearchBuilder[T]) clone() *SearchBuilder[T] {
	nb := *b
	return &nb
}

func (b *SearchBuilder[T]) withWhere(op FilterOp, node FilterNode) *SearchBuilder[T] {
	nb := b.clone()
	l := pushFilterLink(cloneFilterLinkRoot(b.where, op), op, node)
	nb.where = &l
	return nb
}

func (b *SearchBuilder[T]) Where(node FilterNode) *SearchBuilder[T] {
	return b.withWhere(OpAnd, node)
}

func (b *SearchBuilder[T]) WhereEq(field string, value any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Eq(field, value))
}

func (b *SearchBuilder[T]) WhereNeq(field string, value any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Neq(field, value))
}

func (b *SearchBuilder[T]) WhereGt(field string, value any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Gt(field, value))
}

func (b *SearchBuilder[T]) WhereGte(field string, value any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Gte(field, value))
}

func (b *SearchBuilder[T]) WhereLt(field string, value any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Lt(field, value))
}

func (b *SearchBuilder[T]) WhereLte(field string, value any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Lte(field, value))
}

func (b *SearchBuilder[T]) WhereIn(field string, values ...any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, In(field, values))
}

func (b *SearchBuilder[T]) WhereNotIn(field string, values ...any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, NotIn(field, values))
}

func (b *SearchBuilder[T]) WhereInGroups(fields []string, groups [][]any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, InGroups(fields, groups))
}

func (b *SearchBuilder[T]) WhereNotInGroups(fields []string, groups [][]any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, NotInGroups(fields, groups))
}

func (b *SearchBuilder[T]) WhereContains(field, value string) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Contains(field, value))
}

func (b *SearchBuilder[T]) WhereIContains(field, value string) *SearchBuilder[T] {
	return b.withWhere(OpAnd, IContains(field, value))
}

func (b *SearchBuilder[T]) WhereStartsWith(field, value string) *SearchBuilder[T] {
	return b.withWhere(OpAnd, StartsWith(field, value))
}

func (b *SearchBuilder[T]) WhereEndsWith(field, value string) *SearchBuilder[T] {
	return b.withWhere(OpAnd, EndsWith(field, value))
}

func (b *SearchBuilder[T]) WhereArrayContains(field string, value any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, ArrayContains(field, value))
}

func (b *SearchBuilder[T]) WhereExists(field string, present bool) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Exists(field, present))
}

func (b *SearchBuilder[T]) WhereIsNull(field string) *SearchBuilder[T] {
	return b.withWhere(OpAnd, IsNull(field))
}

func (b *SearchBuilder[T]) WhereIsNotNull(field string) *SearchBuilder[T] {
	return b.withWhere(OpAnd, IsNotNull(field))
}

func (b *SearchBuilder[T]) WhereIsEmpty(field string) *SearchBuilder[T] {
	return b.withWhere(OpAnd, IsEmpty(field))
}

func (b *SearchBuilder[T]) WhereBetween(field string, low, high any) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Between(field, low, high))
}

func (b *SearchBuilder[T]) WhereRelation(name string, where *FilterNode) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Relation(name, where))
}

func (b *SearchBuilder[T]) And(node FilterNode) *SearchBuilder[T] {
	return b.withWhere(OpAnd, node)
}

func (b *SearchBuilder[T]) Or(node FilterNode) *SearchBuilder[T] {
	return b.withWhere(OpOr, node)
}

func (b *SearchBuilder[T]) Not(node FilterNode) *SearchBuilder[T] {
	return b.withWhere(OpAnd, Not(node))
}

func (b *SearchBuilder[T]) Include(rel string, opts *IncludeOptions) *SearchBuilder[T] {
	nb := b.clone()
	nb.include = appendOne(b.include, IncludeOf(rel, opts))
	return nb
}

func (b *SearchBuilder[T]) WithInclude(rel string, fn func(*IncludeBuilder) *IncludeBuilder) *SearchBuilder[T] {
	nb := b.clone()
	nb.include = appendOne(b.include, buildIncludeSpec(rel, fn))
	return nb
}

func (b *SearchBuilder[T]) Select(fields ...string) *SearchBuilder[T] {
	nb := b.clone()
	nb.sel = slices.Clone(fields)
	return nb
}

func (b *SearchBuilder[T]) Limit(n int) *SearchBuilder[T] {
	nb := b.clone()
	nb.limit = n
	nb.hasLimit = true
	return nb
}

func (b *SearchBuilder[T]) Offset(n int) *SearchBuilder[T] {
	nb := b.clone()
	nb.offset = n
	nb.hasOff = true
	return nb
}

func (b *SearchBuilder[T]) IncludeTotal(v bool) *SearchBuilder[T] {
	nb := b.clone()
	nb.hasTotal = true
	nb.total = v
	return nb
}

func (b *SearchBuilder[T]) Match(match SearchMatch) *SearchBuilder[T] {
	nb := b.clone()
	nb.match = match
	return nb
}

func (b *SearchBuilder[T]) Languages(languages ...SearchLanguage) *SearchBuilder[T] {
	nb := b.clone()
	nb.langs = slices.Clone(languages)
	return nb
}

func (b *SearchBuilder[T]) Scores(v bool) *SearchBuilder[T] {
	nb := b.clone()
	nb.scores = v
	return nb
}

func (b *SearchBuilder[T]) Vector(field string, vector []float64) *SearchBuilder[T] {
	nb := b.clone()
	nb.vector = &SearchVector{Field: field, Vector: slices.Clone(vector)}
	return nb
}

func (b *SearchBuilder[T]) ToRequest() SearchRequest {
	req := SearchRequest{
		Query:     b.query,
		Where:     b.where.materialize(),
		Match:     b.match,
		Languages: slices.Clone(b.langs),
		Scores:    b.scores,
	}
	if b.vector != nil {
		req.Vector = &SearchVector{Field: b.vector.Field, Vector: slices.Clone(b.vector.Vector)}
	}
	if b.hasLimit {
		req.Limit = Int(b.limit)
	}
	if b.hasOff {
		req.Offset = Int(b.offset)
	}
	if b.hasTotal {
		req.IncludeTotal = Bool(b.total)
	}
	if len(b.include) > 0 {
		req.Include = make([]IncludeSpec, len(b.include))
		for i := range b.include {
			req.Include[i] = cloneInclude(&b.include[i], false)
		}
	}
	if b.sel != nil {
		req.Select = slices.Clone(b.sel)
	}
	return req
}

func (b *SearchBuilder[T]) Run(ctx context.Context) (*QueryResponse[T], error) {
	if b.exec == nil {
		return nil, invalidRequestError("Search builder has no executor.", nil)
	}
	if trimJSSpace(b.query) == "" {
		return nil, validationError("query must be a non-empty string.")
	}
	if b.hasLimit && b.limit < 1 {
		return nil, validationError("limit must be a positive integer.")
	}
	if b.hasOff && b.offset < 0 {
		return nil, validationError("offset must not be negative.")
	}
	req := b.ToRequest()
	opts := &SearchOptions{
		Limit:        req.Limit,
		Offset:       req.Offset,
		Where:        req.Where,
		Include:      req.Include,
		Select:       req.Select,
		IncludeTotal: req.IncludeTotal,
		Match:        req.Match,
		Languages:    req.Languages,
		Scores:       req.Scores,
		Vector:       req.Vector,
	}
	return b.exec(ctx, req.Query, opts)
}

func (b *SearchBuilder[T]) First(ctx context.Context) (*StoredDocument[T], error) {
	nb := b.clone()
	nb.limit = 1
	nb.hasLimit = true
	nb.hasTotal = true
	nb.total = false
	resp, err := nb.Run(ctx)
	if err != nil {
		return nil, err
	}
	if resp == nil || len(resp.Items) == 0 {
		return nil, nil
	}
	return &resp.Items[0], nil
}
