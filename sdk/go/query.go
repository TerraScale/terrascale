package terrascale

import (
	"context"
	"iter"
	"slices"
	"strings"
	"time"
)

func normalizeSortDirection(d SortDirection) SortDirection {
	if d == Asc || d == Desc {
		return d
	}
	return normalizeSortDirectionSlow(d)
}

func normalizeSortDirectionSlow(d SortDirection) SortDirection {
	switch {
	case d == "" || strings.EqualFold(string(d), "asc"):
		return Asc
	case strings.EqualFold(string(d), "desc"):
		return Desc
	}
	return d
}

func ParseSort(input string) SortSpec {
	text := trimJSSpace(input)
	if strings.HasPrefix(text, "-") {
		field := text[1:]
		if trimJSSpace(field) == "" {
			return SortSpec{}
		}
		return SortSpec{Field: field, Direction: Desc}
	}
	field := strings.TrimPrefix(text, "+")
	if trimJSSpace(field) == "" {
		return SortSpec{}
	}
	return SortSpec{Field: field, Direction: Asc}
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
		for i, s := range in.Sort {
			out.Sort[i] = SortSpec{Field: s.Field, Direction: s.Direction, Expr: cloneExprPtr(s.Expr)}
		}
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

func isImmutableFilterNode(n *FilterNode) bool {
	return n.Fields == nil && n.Children == nil && n.RelationFilter == nil && n.Args == nil && isScalarFilterValue(n.Value)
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
		src := &links[n-1-i].node
		if isImmutableFilterNode(src) {
			buf[i] = *src
		} else {
			buf[i] = cloneFilter(src)
		}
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
	n := 0
	for x := l; x != nil; x = x.prev {
		n++
	}
	out := make([]SortSpec, n)
	for x := l; x != nil; x = x.prev {
		n--
		s := x.spec
		if s.Direction != Asc && s.Direction != Desc {
			s.Direction = normalizeSortDirectionSlow(s.Direction)
		}
		s.Expr = cloneExprPtr(s.Expr)
		out[n] = s
	}
	return out
}

func pushFilterLink(prev *filterLink, op FilterOp, node FilterNode) filterLink {
	l := filterLink{prev: prev, op: op, node: cloneFilter(&node), n: 1}
	if prev != nil {
		l.n = prev.n + 1
	}
	return l
}

func cloneFilterLinkRoot(prev *filterLink, op FilterOp) *filterLink {
	if prev != nil && prev.prev == nil && prev.node.Op == op && prev.node.Children != nil {
		first := *prev
		first.node.Children = slices.Clone(first.node.Children)
		return &first
	}
	return prev
}

func pushSortLink(prev *sortLink, spec SortSpec) sortLink {
	spec.Expr = cloneExprPtr(spec.Expr)
	l := sortLink{prev: prev, spec: spec, n: 1}
	if prev != nil {
		l.n = prev.n + 1
	}
	return l
}

type QueryWatcher[T any] func(ctx context.Context, query *QueryBuilder[T], opts *LiveSessionOptions) (*LiveQuery, error)

type QueryBuilder[T any] struct {
	exec  QueryExecutor[T]
	watch QueryWatcher[T]
	tape  *queryTape[T]
	st    queryState
}

func NewQueryBuilder[T any](exec QueryExecutor[T]) *QueryBuilder[T] {
	return NewBoundQueryBuilder(exec, nil)
}

func NewBoundQueryBuilder[T any](exec QueryExecutor[T], watch QueryWatcher[T]) *QueryBuilder[T] {
	t := new(queryTape[T])
	b := &t.builders[0]
	b.exec = exec
	b.watch = watch
	b.tape = t
	return b
}

func (b *QueryBuilder[T]) clone() *QueryBuilder[T] {
	nb := *b
	nb.tape = nil
	nw := b.st.nWhere()
	ns := b.st.nSort()
	if nw > 0 && b.tape != nil {
		nb.st.where = flushTapeWhere(b.tape.where[:nw], b.tape.whereOps[:nw], b.st.where)
		nb.st.pack &^= uint64(qNWhereMask) << qNWhereShift
	}
	if ns > 0 && b.tape != nil {
		nb.st.sort = flushTapeSort(b.tape.sort[:ns], b.tape.sortDirs[:ns], b.st.sort)
		nb.st.pack &^= uint64(qNSortMask) << qNSortShift
	}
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
	if nw := b.st.nWhere(); nw > 0 && b.tape != nil {
		prev = flushTapeWhere(b.tape.where[:nw], b.tape.whereOps[:nw], prev)
	}
	if prev == nil && node.Children != nil {
		node.Children = slices.Clone(node.Children)
	}
	x := &builderWhere[T]{b: *b, l: filterLink{prev: prev, op: op, node: node}}
	x.b.st.where = &x.l
	x.b.st.pack &^= uint64(qNWhereMask) << qNWhereShift
	return &x.b
}

func (b *QueryBuilder[T]) pushLeaf(op uint8, field string, value any) *QueryBuilder[T] {
	if t := b.tape; t != nil && b.st.where == nil && b.st.sort == nil && b.st.ext == nil {
		pack := b.st.pack
		seq := uint32(pack & qSeqMask)
		nw := uint8((pack >> qNWhereShift) & qNWhereMask)
		if seq+1 < tapeMaxBuilder && nw < tapeMaxWhere && t.seq.CompareAndSwap(seq, seq+1) {
			t.where[nw] = qKV{field: field, value: value}
			t.whereOps[nw] = op
			nb := &t.builders[seq+1]
			nb.exec = b.exec
			nb.watch = b.watch
			nb.tape = t
			nb.st.pack = (pack &^ (qSeqMask | (uint64(qNWhereMask) << qNWhereShift))) | uint64(seq+1) | (uint64(nw+1) << qNWhereShift)
			return nb
		}
	}
	return b.withWhere(OpAnd, qKV{field: field, value: value}.toFilterNode(op))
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
	switch value.(type) {
	case time.Time, *time.Time, []any, []time.Time, []*time.Time, map[string]any, map[string]time.Time:
		value = toFilterValueSlow(value)
	}
	return b.pushLeaf(qOpEq, field, value)
}

func (b *QueryBuilder[T]) WhereNeq(field string, value any) *QueryBuilder[T] {
	switch value.(type) {
	case time.Time, *time.Time, []any, []time.Time, []*time.Time, map[string]any, map[string]time.Time:
		value = toFilterValueSlow(value)
	}
	return b.pushLeaf(qOpNeq, field, value)
}

func (b *QueryBuilder[T]) WhereGt(field string, value any) *QueryBuilder[T] {
	switch value.(type) {
	case time.Time, *time.Time, []any, []time.Time, []*time.Time, map[string]any, map[string]time.Time:
		value = toFilterValueSlow(value)
	}
	return b.pushLeaf(qOpGt, field, value)
}

func (b *QueryBuilder[T]) WhereGte(field string, value any) *QueryBuilder[T] {
	switch value.(type) {
	case time.Time, *time.Time, []any, []time.Time, []*time.Time, map[string]any, map[string]time.Time:
		value = toFilterValueSlow(value)
	}
	return b.pushLeaf(qOpGte, field, value)
}

func (b *QueryBuilder[T]) WhereLt(field string, value any) *QueryBuilder[T] {
	switch value.(type) {
	case time.Time, *time.Time, []any, []time.Time, []*time.Time, map[string]any, map[string]time.Time:
		value = toFilterValueSlow(value)
	}
	return b.pushLeaf(qOpLt, field, value)
}

func (b *QueryBuilder[T]) WhereLte(field string, value any) *QueryBuilder[T] {
	switch value.(type) {
	case time.Time, *time.Time, []any, []time.Time, []*time.Time, map[string]any, map[string]time.Time:
		value = toFilterValueSlow(value)
	}
	return b.pushLeaf(qOpLte, field, value)
}

func (b *QueryBuilder[T]) WhereIn(field string, values ...any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, In(field, values))
}

func (b *QueryBuilder[T]) WhereNotIn(field string, values ...any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, NotIn(field, values))
}

func (b *QueryBuilder[T]) WhereInGroups(fields []string, groups [][]any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, InGroups(fields, groups))
}

func (b *QueryBuilder[T]) WhereNotInGroups(fields []string, groups [][]any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, NotInGroups(fields, groups))
}

func QueryWhereIn[D, T any](q *QueryBuilder[D], field string, values []T) *QueryBuilder[D] {
	return q.withWhere(OpAnd, InOf(field, values))
}

func QueryWhereNotIn[D, T any](q *QueryBuilder[D], field string, values []T) *QueryBuilder[D] {
	return q.withWhere(OpAnd, NotInOf(field, values))
}

func (b *QueryBuilder[T]) WhereContains(field, value string) *QueryBuilder[T] {
	return b.pushLeaf(qOpContains, field, value)
}

func (b *QueryBuilder[T]) WhereIContains(field, value string) *QueryBuilder[T] {
	return b.pushLeaf(qOpIContains, field, value)
}

func (b *QueryBuilder[T]) WhereStartsWith(field, value string) *QueryBuilder[T] {
	return b.pushLeaf(qOpStartsWith, field, value)
}

func (b *QueryBuilder[T]) WhereEndsWith(field, value string) *QueryBuilder[T] {
	return b.pushLeaf(qOpEndsWith, field, value)
}

func (b *QueryBuilder[T]) WhereArrayContains(field string, value any) *QueryBuilder[T] {
	switch value.(type) {
	case time.Time, *time.Time, []any, []time.Time, []*time.Time, map[string]any, map[string]time.Time:
		value = toFilterValueSlow(value)
	}
	return b.pushLeaf(qOpArrayContains, field, value)
}

func (b *QueryBuilder[T]) WhereExists(field string, present bool) *QueryBuilder[T] {
	return b.pushLeaf(qOpExists, field, present)
}

func (b *QueryBuilder[T]) WhereIsNull(field string) *QueryBuilder[T] {
	return b.pushLeaf(qOpIsNull, field, nil)
}

func (b *QueryBuilder[T]) WhereIsNotNull(field string) *QueryBuilder[T] {
	return b.pushLeaf(qOpIsNotNull, field, nil)
}

func (b *QueryBuilder[T]) Sort(field string, dir SortDirection) *QueryBuilder[T] {
	if t := b.tape; t != nil && b.st.sort == nil && b.st.where == nil && b.st.ext == nil && (dir == Asc || dir == Desc) {
		pack := b.st.pack
		seq := uint32(pack & qSeqMask)
		ns := uint8((pack >> qNSortShift) & qNSortMask)
		if seq+1 < tapeMaxBuilder && ns < tapeMaxSort && t.seq.CompareAndSwap(seq, seq+1) {
			t.sort[ns] = field
			if dir == Desc {
				t.sortDirs[ns] = 1
			}
			nb := &t.builders[seq+1]
			nb.exec = b.exec
			nb.watch = b.watch
			nb.tape = t
			nb.st.pack = (pack &^ (qSeqMask | (uint64(qNSortMask) << qNSortShift))) | uint64(seq+1) | (uint64(ns+1) << qNSortShift)
			return nb
		}
	}
	prev := b.st.sort
	if ns := b.st.nSort(); ns > 0 && b.tape != nil {
		prev = flushTapeSort(b.tape.sort[:ns], b.tape.sortDirs[:ns], prev)
	}
	x := &builderSort[T]{b: *b, l: sortLink{prev: prev, spec: SortSpec{Field: field, Direction: dir}}}
	x.b.st.sort = &x.l
	x.b.st.pack &^= uint64(qNSortMask) << qNSortShift
	return &x.b
}

func (b *QueryBuilder[T]) SortAsc(field string) *QueryBuilder[T] {
	return b.Sort(field, Asc)
}

func (b *QueryBuilder[T]) SortDesc(field string) *QueryBuilder[T] {
	return b.Sort(field, Desc)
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

func (b *QueryBuilder[T]) WithInclude(rel string, fn func(*IncludeBuilder) *IncludeBuilder) *QueryBuilder[T] {
	nb := b.clone()
	ext := b.extCopy()
	ext.include = appendOne(ext.include, buildIncludeSpec(rel, fn))
	nb.st.ext = ext
	return nb
}

func (b *QueryBuilder[T]) IncludeRelation(relations ...string) *QueryBuilder[T] {
	if len(relations) == 0 {
		return b.clone()
	}
	nb := b.clone()
	ext := b.extCopy()
	out := make([]IncludeSpec, len(ext.include)+len(relations))
	copy(out, ext.include)
	for i, rel := range relations {
		out[len(ext.include)+i] = IncludeSpec{Relation: rel}
	}
	ext.include = out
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
	if t := b.tape; t != nil && b.st.where == nil && b.st.sort == nil && b.st.ext == nil && uint(n) <= qLimitMask {
		pack := b.st.pack
		seq := uint32(pack & qSeqMask)
		if seq+1 < tapeMaxBuilder && t.seq.CompareAndSwap(seq, seq+1) {
			nb := &t.builders[seq+1]
			nb.exec = b.exec
			nb.watch = b.watch
			nb.tape = t
			nb.st.pack = (pack &^ (qSeqMask | (uint64(qLimitMask) << qLimitShift))) | uint64(seq+1) | (uint64(queryHasLimit) << qFlagsShift) | (uint64(n) << qLimitShift)
			return nb
		}
	}
	nb := b.clone()
	nb.st.setLimit(n)
	return nb
}

func (b *QueryBuilder[T]) Offset(n int) *QueryBuilder[T] {
	if t := b.tape; t != nil && b.st.where == nil && b.st.sort == nil && b.st.ext == nil && uint(n) <= qOffsetMask {
		pack := b.st.pack
		seq := uint32(pack & qSeqMask)
		if seq+1 < tapeMaxBuilder && t.seq.CompareAndSwap(seq, seq+1) {
			nb := &t.builders[seq+1]
			nb.exec = b.exec
			nb.watch = b.watch
			nb.tape = t
			nb.st.pack = (pack &^ (qSeqMask | (uint64(qOffsetMask) << qOffsetShift))) | uint64(seq+1) | (uint64(queryHasOffset) << qFlagsShift) | (uint64(n) << qOffsetShift)
			return nb
		}
	}
	nb := b.clone()
	nb.st.setOffset(n)
	return nb
}

func (b *QueryBuilder[T]) Cursor(c string) *QueryBuilder[T] {
	nb := b.clone()
	ext := b.extCopy()
	ext.cursor = c
	nb.st.ext = ext
	return nb
}

func (b *QueryBuilder[T]) IncludeTotal(v bool) *QueryBuilder[T] {
	nb := b.clone()
	nb.st.setTotal(v)
	return nb
}

func (b *QueryBuilder[T]) ToRequest() QueryRequest {
	st := &b.st
	nw := st.nWhere()
	ns := st.nSort()
	if t := b.tape; t != nil && st.where == nil && st.sort == nil && st.ext == nil && nw > 0 && nw <= tapeMaxWhere && ns <= tapeMaxSort {
		return buildTapeRequest(t, st)
	}
	var req QueryRequest
	if t := b.tape; t != nil && (nw > 0 || ns > 0) {
		where := st.where
		if nw > 0 {
			where = flushTapeWhere(t.where[:nw], t.whereOps[:nw], where)
		}
		sort := st.sort
		if ns > 0 {
			sort = flushTapeSort(t.sort[:ns], t.sortDirs[:ns], sort)
		}
		req.Where = where.materialize()
		req.Sort = sort.slice()
	} else {
		req.Where = st.where.materialize()
		req.Sort = st.sort.slice()
	}
	if st.ext != nil {
		st.applyExt(&req)
	}
	if st.flags() != 0 {
		st.applyFlags(&req)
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
	nb.st.setLimit(1)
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
			ext := nb.extCopy()
			ext.cursor = cursor
			nb.st.ext = ext
			nb.st.clearOffset()
			nb.st.setTotal(false)
			return nb.runPage(ctx)
		}
		for page, err := range StreamCursorPages(ctx, b.st.cursor(), fetch) {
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
		for page, err := range b.IncludeTotal(false).StreamPages(ctx) {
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
