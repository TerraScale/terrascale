package terrascale

import (
	"context"
	"iter"
	"slices"
	"strings"
)

func normalizeSortDirection(d SortDirection) SortDirection {
	switch {
	case d == "" || d == Asc || strings.EqualFold(string(d), "asc"):
		return Asc
	case d == Desc || strings.EqualFold(string(d), "desc"):
		return Desc
	}
	return d
}

func ParseSort(input string) SortSpec {
	text := trimJSSpace(input)
	if strings.HasPrefix(text, "-") {
		return SortSpec{Field: text[1:], Direction: Desc}
	}
	return SortSpec{Field: strings.TrimPrefix(text, "+"), Direction: Asc}
}

func normalizeSorts(sorts []SortSpec) []SortSpec {
	if sorts == nil {
		return nil
	}
	out := make([]SortSpec, len(sorts))
	for i, s := range sorts {
		out[i] = SortSpec{Field: s.Field, Direction: normalizeSortDirection(s.Direction), Expr: cloneExprPtr(s.Expr)}
	}
	return out
}

func Metric(as string, fn AggregateFunction, field string) AggregateMetric {
	switch strings.ToLower(string(fn)) {
	case "count":
		fn = AggCount
	case "sum":
		fn = AggSum
	case "avg":
		fn = AggAvg
	case "min":
		fn = AggMin
	case "max":
		fn = AggMax
	}
	return AggregateMetric{As: as, Function: fn, Field: field}
}

type IncludeOptions struct {
	As      string
	Where   *FilterNode
	Sort    []SortSpec
	Limit   *int
	Include []IncludeSpec
}

func IncludeOf(relation string, opts *IncludeOptions) IncludeSpec {
	spec := IncludeSpec{Relation: relation}
	if opts == nil {
		return spec
	}
	spec.As = opts.As
	spec.Where = cloneFilterPtr(opts.Where)
	spec.Sort = normalizeSorts(opts.Sort)
	if opts.Limit != nil {
		spec.Limit = Int(*opts.Limit)
	}
	if opts.Include != nil {
		spec.Include = make([]IncludeSpec, len(opts.Include))
		for i := range opts.Include {
			spec.Include[i] = cloneInclude(&opts.Include[i], true)
		}
	}
	return spec
}

func cloneInclude(in *IncludeSpec, normalize bool) IncludeSpec {
	out := IncludeSpec{Relation: in.Relation, As: in.As, Where: cloneFilterPtr(in.Where)}
	if normalize {
		out.Sort = normalizeSorts(in.Sort)
	} else if in.Sort != nil {
		out.Sort = make([]SortSpec, len(in.Sort))
		copy(out.Sort, in.Sort)
	}
	if in.Limit != nil {
		out.Limit = Int(*in.Limit)
	}
	if in.Include != nil {
		out.Include = make([]IncludeSpec, len(in.Include))
		for i := range in.Include {
			out.Include[i] = cloneInclude(&in.Include[i], normalize)
		}
	}
	return out
}

func appendOne[E any](s []E, v E) []E {
	out := make([]E, len(s)+1)
	copy(out, s)
	out[len(s)] = v
	return out
}

type QueryExecutor[T any] func(ctx context.Context, req QueryRequest) (*QueryResponse[T], error)

type filterLink struct {
	prev *filterLink
	op   FilterOp
	node FilterNode
	n    int
}

func (l *filterLink) materialize() *FilterNode {
	if l == nil {
		return nil
	}
	var stack [16]*filterLink
	links := stack[:0]
	for x := l; x != nil; x = x.prev {
		links = append(links, x)
	}
	if flat := materializeFlat(links); flat != nil {
		return flat
	}
	cur := cloneFilter(&links[len(links)-1].node)
	for i := len(links) - 2; i >= 0; i-- {
		x := links[i]
		if cur.Op == x.op && cur.Children != nil {
			cur.Children = append(cur.Children, cloneFilter(&x.node))
			continue
		}
		kids := make([]FilterNode, 2, i+2)
		kids[0], kids[1] = cur, cloneFilter(&x.node)
		cur = FilterNode{Op: x.op, Children: kids}
	}
	return &cur
}

func materializeFlat(links []*filterLink) *FilterNode {
	n := len(links)
	if n < 2 || links[n-1].node.Children != nil {
		return nil
	}
	op := links[0].op
	for i := 0; i < n-1; i++ {
		if links[i].op != op {
			return nil
		}
	}
	buf := make([]FilterNode, n+1)
	for i := range n {
		buf[i] = cloneFilter(&links[n-1-i].node)
	}
	buf[n] = FilterNode{Op: op, Children: buf[:n:n]}
	return &buf[n]
}

type sortLink struct {
	prev *sortLink
	spec SortSpec
	n    int
}

func (l *sortLink) slice() []SortSpec {
	if l == nil {
		return nil
	}
	out := make([]SortSpec, l.n)
	for x := l; x != nil; x = x.prev {
		out[x.n-1] = x.spec
	}
	return out
}

type queryExt struct {
	include []IncludeSpec
	sel     []string
	selExpr []SelectExpr
}

const (
	queryHasLimit uint8 = 1 << iota
	queryHasOffset
	queryHasTotal
	queryTotal
)

type queryState struct {
	where  *filterLink
	sort   *sortLink
	ext    *queryExt
	cursor string
	limit  int
	offset int
	flags  uint8
}

type QueryWatcher[T any] func(ctx context.Context, query *QueryBuilder[T], opts *LiveSessionOptions) (*LiveQuery, error)

type QueryBuilder[T any] struct {
	exec  QueryExecutor[T]
	watch QueryWatcher[T]
	st    queryState
}

func NewQueryBuilder[T any](exec QueryExecutor[T]) *QueryBuilder[T] {
	return &QueryBuilder[T]{exec: exec}
}

func NewBoundQueryBuilder[T any](exec QueryExecutor[T], watch QueryWatcher[T]) *QueryBuilder[T] {
	return &QueryBuilder[T]{exec: exec, watch: watch}
}

func (b *QueryBuilder[T]) clone() *QueryBuilder[T] {
	nb := *b
	return &nb
}

type builderWhere[T any] struct {
	b QueryBuilder[T]
	l filterLink
}

type builderSort[T any] struct {
	b QueryBuilder[T]
	l sortLink
}

func (b *QueryBuilder[T]) withWhere(op FilterOp, node FilterNode) *QueryBuilder[T] {
	prev := b.st.where
	if prev != nil && prev.prev == nil && prev.node.Op == op && prev.node.Children != nil {
		first := *prev
		first.node.Children = slices.Clone(first.node.Children)
		prev = &first
	}
	x := &builderWhere[T]{b: *b, l: filterLink{prev: prev, op: op, node: node, n: 1}}
	if prev != nil {
		x.l.n = prev.n + 1
	}
	x.b.st.where = &x.l
	return &x.b
}

func (b *QueryBuilder[T]) Where(node FilterNode) *QueryBuilder[T] {
	return b.withWhere(OpAnd, node)
}

func (b *QueryBuilder[T]) And(node FilterNode) *QueryBuilder[T] {
	return b.withWhere(OpAnd, node)
}

func (b *QueryBuilder[T]) Or(node FilterNode) *QueryBuilder[T] {
	return b.withWhere(OpOr, node)
}

func (b *QueryBuilder[T]) Not(node FilterNode) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Not(node))
}

func (b *QueryBuilder[T]) WhereRelation(name string, where *FilterNode) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Relation(name, where))
}

func (b *QueryBuilder[T]) WhereEq(field string, value any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Eq(field, value))
}

func (b *QueryBuilder[T]) WhereNeq(field string, value any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Neq(field, value))
}

func (b *QueryBuilder[T]) WhereGt(field string, value any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Gt(field, value))
}

func (b *QueryBuilder[T]) WhereGte(field string, value any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Gte(field, value))
}

func (b *QueryBuilder[T]) WhereLt(field string, value any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Lt(field, value))
}

func (b *QueryBuilder[T]) WhereLte(field string, value any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Lte(field, value))
}

func (b *QueryBuilder[T]) WhereIn(field string, values ...any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, In(field, values))
}

func (b *QueryBuilder[T]) WhereNotIn(field string, values ...any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, NotIn(field, values))
}

func (b *QueryBuilder[T]) WhereContains(field, value string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Contains(field, value))
}

func (b *QueryBuilder[T]) WhereIContains(field, value string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, IContains(field, value))
}

func (b *QueryBuilder[T]) WhereStartsWith(field, value string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, StartsWith(field, value))
}

func (b *QueryBuilder[T]) WhereEndsWith(field, value string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, EndsWith(field, value))
}

func (b *QueryBuilder[T]) WhereArrayContains(field string, value any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, ArrayContains(field, value))
}

func (b *QueryBuilder[T]) WhereExists(field string, present bool) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Exists(field, present))
}

func (b *QueryBuilder[T]) WhereIsNull(field string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, IsNull(field))
}

func (b *QueryBuilder[T]) WhereIsNotNull(field string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, IsNotNull(field))
}

func (b *QueryBuilder[T]) Sort(field string, dir SortDirection) *QueryBuilder[T] {
	x := &builderSort[T]{b: *b, l: sortLink{prev: b.st.sort, spec: SortSpec{Field: field, Direction: normalizeSortDirection(dir)}, n: 1}}
	if b.st.sort != nil {
		x.l.n = b.st.sort.n + 1
	}
	x.b.st.sort = &x.l
	return &x.b
}

func (b *QueryBuilder[T]) extCopy() *queryExt {
	if b.st.ext == nil {
		return &queryExt{}
	}
	ext := *b.st.ext
	return &ext
}

func (b *QueryBuilder[T]) Include(relation string, opts *IncludeOptions) *QueryBuilder[T] {
	nb := b.clone()
	ext := b.extCopy()
	ext.include = appendOne(ext.include, IncludeOf(relation, opts))
	nb.st.ext = ext
	return nb
}

func (b *QueryBuilder[T]) Select(fields ...string) *QueryBuilder[T] {
	nb := b.clone()
	ext := b.extCopy()
	ext.sel = make([]string, len(fields))
	copy(ext.sel, fields)
	nb.st.ext = ext
	return nb
}

func (b *QueryBuilder[T]) Limit(n int) *QueryBuilder[T] {
	nb := *b
	nb.st.limit = n
	nb.st.flags |= queryHasLimit
	return &nb
}

func (b *QueryBuilder[T]) Offset(n int) *QueryBuilder[T] {
	nb := *b
	nb.st.offset = n
	nb.st.flags |= queryHasOffset
	return &nb
}

func (b *QueryBuilder[T]) Cursor(c string) *QueryBuilder[T] {
	nb := b.clone()
	nb.st.cursor = c
	return nb
}

func (b *QueryBuilder[T]) IncludeTotal(v bool) *QueryBuilder[T] {
	nb := b.clone()
	nb.st.setTotal(v)
	return nb
}

func (st *queryState) setTotal(v bool) {
	st.flags = st.flags&^queryTotal | queryHasTotal
	if v {
		st.flags |= queryTotal
	}
}

func (b *QueryBuilder[T]) ToRequest() QueryRequest {
	st := &b.st
	req := QueryRequest{Where: st.where.materialize(), Sort: st.sort.slice(), Cursor: st.cursor}
	if ext := st.ext; ext != nil {
		if len(ext.include) > 0 {
			req.Include = make([]IncludeSpec, len(ext.include))
			for i := range ext.include {
				req.Include[i] = cloneInclude(&ext.include[i], false)
			}
		}
		if ext.sel != nil {
			req.Select = make([]string, len(ext.sel))
			copy(req.Select, ext.sel)
		}
		req.SelectExprs = cloneSelectExprs(ext.selExpr)
	}
	switch st.flags & (queryHasLimit | queryHasOffset) {
	case queryHasLimit | queryHasOffset:
		pair := new([2]int)
		pair[0], pair[1] = st.limit, st.offset
		req.Limit, req.Offset = &pair[0], &pair[1]
	case queryHasLimit:
		req.Limit = Int(st.limit)
	case queryHasOffset:
		req.Offset = Int(st.offset)
	}
	if st.flags&queryHasTotal != 0 {
		req.IncludeTotal = Bool(st.flags&queryTotal != 0)
	}
	return req
}

func (b *QueryBuilder[T]) Run(ctx context.Context) (*QueryResponse[T], error) {
	if b.exec == nil {
		return nil, invalidRequestError("Query builder has no executor.", nil)
	}
	return b.exec(ctx, b.ToRequest())
}

func (b *QueryBuilder[T]) Watch(ctx context.Context, opts *LiveSessionOptions) (*LiveQuery, error) {
	if b.watch == nil {
		return nil, invalidRequestError("Query builder is not bound to a collection.", nil)
	}
	if ctx != nil {
		if err := ctx.Err(); err != nil {
			return nil, contextError(ctx, err)
		}
	}
	live, err := b.watch(ctx, b, opts)
	if err != nil {
		if live != nil {
			live.Close()
		}
		return nil, err
	}
	return live, nil
}

func (b *QueryBuilder[T]) First(ctx context.Context) (*StoredDocument[T], error) {
	nb := b.clone()
	nb.st.limit = 1
	nb.st.flags |= queryHasLimit
	nb.st.setTotal(false)
	resp, err := nb.Run(ctx)
	if err != nil {
		return nil, err
	}
	if resp == nil || len(resp.Items) == 0 {
		return nil, nil
	}
	return &resp.Items[0], nil
}

func (b *QueryBuilder[T]) runPage(ctx context.Context) (*QueryResponse[T], error) {
	resp, err := b.Run(ctx)
	if err == nil && resp == nil {
		resp = &QueryResponse[T]{}
	}
	return resp, err
}

func (b *QueryBuilder[T]) StreamPages(ctx context.Context) iter.Seq2[*QueryResponse[T], error] {
	if ctx == nil {
		ctx = context.Background()
	}
	return func(yield func(*QueryResponse[T], error) bool) {
		first := true
		fetch := func(ctx context.Context, cursor string) (*QueryResponse[T], error) {
			if first {
				first = false
				return b.runPage(ctx)
			}
			nb := b.clone()
			nb.st.cursor = cursor
			nb.st.offset = 0
			nb.st.flags &^= queryHasOffset
			return nb.runPage(ctx)
		}
		for page, err := range StreamCursorPages(ctx, b.st.cursor, fetch) {
			if !yield(page, err) {
				return
			}
		}
	}
}

func (b *QueryBuilder[T]) StreamItems(ctx context.Context) iter.Seq2[*StoredDocument[T], error] {
	if ctx == nil {
		ctx = context.Background()
	}
	return func(yield func(*StoredDocument[T], error) bool) {
		for page, err := range b.StreamPages(ctx) {
			if err != nil {
				yield(nil, err)
				return
			}
			for i := range page.Items {
				if err := ctx.Err(); err != nil {
					yield(nil, contextError(ctx, err))
					return
				}
				if !yield(&page.Items[i], nil) {
					return
				}
			}
		}
	}
}
