package terrascale

const (
	OpBetween FilterOp = "Between"
	OpIsEmpty FilterOp = "IsEmpty"
)

func FilterArgs(op FilterOp, args ...Expr) FilterNode {
	out := make([]Expr, len(args))
	for i := range args {
		out[i] = cloneExpr(&args[i])
	}
	return FilterNode{Op: op, Args: out}
}

func Compare(op FilterOp, left, right Expr) FilterNode {
	return FilterArgs(op, left, right)
}

func CompareFields(op FilterOp, left, right string) FilterNode {
	return FilterArgs(op, ExprField(left), ExprField(right))
}

func Between(field string, low, high any) FilterNode {
	return FilterNode{Op: OpBetween, Field: field, Value: []any{toFilterValue(low), toFilterValue(high)}, HasValue: true}
}

func BetweenExpr(x, low, high Expr) FilterNode {
	return FilterArgs(OpBetween, x, low, high)
}

func IsEmpty(field string) FilterNode {
	return FilterNode{Op: OpIsEmpty, Field: field}
}

func IsEmptyExpr(x Expr) FilterNode {
	return FilterArgs(OpIsEmpty, x)
}

func IsJSONNull(field string) FilterNode {
	return IsJSONNullExpr(ExprField(field))
}

func IsJSONNullExpr(x Expr) FilterNode {
	return Compare(OpEq, ExprTypeOf(x), ExprValue(string(JSONTypeNull)))
}

func IsMissing(field string) FilterNode {
	return IsMissingExpr(ExprField(field))
}

func IsMissingExpr(x Expr) FilterNode {
	return Compare(OpEq, ExprTypeOf(x), ExprValue("missing"))
}

func InExpr(x Expr, values []any) FilterNode {
	return FilterArgs(OpIn, x, ExprValue(append([]any(nil), values...)))
}

func NotInExpr(x Expr, values []any) FilterNode {
	return FilterArgs(OpNotIn, x, ExprValue(append([]any(nil), values...)))
}

func (b *QueryBuilder[T]) WhereCompare(op FilterOp, left, right Expr) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Compare(op, left, right))
}

func (b *QueryBuilder[T]) WhereFields(op FilterOp, left, right string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, CompareFields(op, left, right))
}

func (b *QueryBuilder[T]) WhereBetween(field string, low, high any) *QueryBuilder[T] {
	return b.withWhere(OpAnd, Between(field, low, high))
}

func (b *QueryBuilder[T]) WhereBetweenExpr(expr, min, max Expr) *QueryBuilder[T] {
	return b.withWhere(OpAnd, BetweenExpr(expr, min, max))
}

func (b *QueryBuilder[T]) WhereIsEmpty(field string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, IsEmpty(field))
}

func (b *QueryBuilder[T]) WhereIsEmptyExpr(expr Expr) *QueryBuilder[T] {
	return b.withWhere(OpAnd, IsEmptyExpr(expr))
}

func (b *QueryBuilder[T]) WhereIsJSONNull(field string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, IsJSONNull(field))
}

func (b *QueryBuilder[T]) WhereIsMissing(field string) *QueryBuilder[T] {
	return b.withWhere(OpAnd, IsMissing(field))
}

func (b *QueryBuilder[T]) SelectExpr(as string, expr Expr) *QueryBuilder[T] {
	nb := b.clone()
	ext := b.extCopy()
	ext.selExpr = appendOne(ext.selExpr, Computed(as, expr))
	nb.st.ext = ext
	return nb
}

func (b *QueryBuilder[T]) SortExpr(expr Expr, dir SortDirection) *QueryBuilder[T] {
	e := cloneExpr(&expr)
	x := &builderSort[T]{b: *b, l: sortLink{prev: b.st.sort, spec: SortSpec{Expr: &e, Direction: normalizeSortDirection(dir)}, n: 1}}
	if b.st.sort != nil {
		x.l.n = b.st.sort.n + 1
	}
	x.b.st.sort = &x.l
	return &x.b
}

func (b *QueryBuilder[T]) SortExprAsc(expr Expr) *QueryBuilder[T] {
	return b.SortExpr(expr, Asc)
}

func (b *QueryBuilder[T]) SortExprDesc(expr Expr) *QueryBuilder[T] {
	return b.SortExpr(expr, Desc)
}
