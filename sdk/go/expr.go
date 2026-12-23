package terrascale

type ExprOp string

const (
	ExprOpAdd       ExprOp = "Add"
	ExprOpSub       ExprOp = "Sub"
	ExprOpMul       ExprOp = "Mul"
	ExprOpDiv       ExprOp = "Div"
	ExprOpIntDiv    ExprOp = "IntDiv"
	ExprOpMod       ExprOp = "Mod"
	ExprOpNeg       ExprOp = "Neg"
	ExprOpAbs       ExprOp = "Abs"
	ExprOpRound     ExprOp = "Round"
	ExprOpFloor     ExprOp = "Floor"
	ExprOpCeil      ExprOp = "Ceil"
	ExprOpLeast     ExprOp = "Least"
	ExprOpGreatest  ExprOp = "Greatest"
	ExprOpIf        ExprOp = "If"
	ExprOpCoalesce  ExprOp = "Coalesce"
	ExprOpConcat    ExprOp = "Concat"
	ExprOpLength    ExprOp = "Length"
	ExprOpSubstring ExprOp = "Substring"
	ExprOpTrim      ExprOp = "Trim"
	ExprOpYear      ExprOp = "Year"
	ExprOpMonth     ExprOp = "Month"
	ExprOpDay       ExprOp = "Day"
	ExprOpHour      ExprOp = "Hour"
	ExprOpMinute    ExprOp = "Minute"
	ExprOpWeekday   ExprOp = "Weekday"
	ExprOpDateTrunc ExprOp = "DateTrunc"
	ExprOpDateAdd   ExprOp = "DateAdd"
	ExprOpDateDiff  ExprOp = "DateDiff"
	ExprOpNow       ExprOp = "Now"
	ExprOpSize      ExprOp = "Size"
	ExprOpTypeOf    ExprOp = "TypeOf"
)

type Expr struct {
	Field    string
	Value    any
	HasValue bool
	Type     FieldType
	Op       ExprOp
	Args     []Expr
	Cond     *FilterNode
}

func ExprField(name string) Expr {
	return Expr{Field: name}
}

func ExprValue(value any) Expr {
	return Expr{Value: toFilterValue(value), HasValue: true}
}

func ExprTypedValue(value any, typ FieldType) Expr {
	return Expr{Value: toFilterValue(value), HasValue: true, Type: typ}
}

func ExprCond(node FilterNode) Expr {
	inner := cloneFilter(&node)
	return Expr{Cond: &inner}
}

func ExprCall(op ExprOp, args ...Expr) Expr {
	out := make([]Expr, len(args))
	for i := range args {
		out[i] = cloneExpr(&args[i])
	}
	return Expr{Op: op, Args: out}
}

func ExprAdd(args ...Expr) Expr { return ExprCall(ExprOpAdd, args...) }

func ExprSub(a, b Expr) Expr { return ExprCall(ExprOpSub, a, b) }

func ExprMul(args ...Expr) Expr { return ExprCall(ExprOpMul, args...) }

func ExprDiv(a, b Expr) Expr { return ExprCall(ExprOpDiv, a, b) }

func ExprIntDiv(a, b Expr) Expr { return ExprCall(ExprOpIntDiv, a, b) }

func ExprMod(a, b Expr) Expr { return ExprCall(ExprOpMod, a, b) }

func ExprNeg(x Expr) Expr { return ExprCall(ExprOpNeg, x) }

func ExprAbs(x Expr) Expr { return ExprCall(ExprOpAbs, x) }

func ExprRound(x Expr, digits ...int) Expr {
	if len(digits) > 0 {
		return ExprCall(ExprOpRound, x, ExprValue(digits[0]))
	}
	return ExprCall(ExprOpRound, x)
}

func ExprFloor(x Expr) Expr { return ExprCall(ExprOpFloor, x) }

func ExprCeil(x Expr) Expr { return ExprCall(ExprOpCeil, x) }

func ExprLeast(args ...Expr) Expr { return ExprCall(ExprOpLeast, args...) }

func ExprGreatest(args ...Expr) Expr { return ExprCall(ExprOpGreatest, args...) }

func ExprIf(cond, then, otherwise Expr) Expr { return ExprCall(ExprOpIf, cond, then, otherwise) }

func ExprCoalesce(args ...Expr) Expr { return ExprCall(ExprOpCoalesce, args...) }

func ExprConcat(args ...Expr) Expr { return ExprCall(ExprOpConcat, args...) }

func ExprLength(x Expr) Expr { return ExprCall(ExprOpLength, x) }

func ExprSubstring(text, start Expr, length ...Expr) Expr {
	if len(length) > 0 {
		return ExprCall(ExprOpSubstring, text, start, length[0])
	}
	return ExprCall(ExprOpSubstring, text, start)
}

func ExprTrim(x Expr) Expr { return ExprCall(ExprOpTrim, x) }

func zoned(op ExprOp, dt Expr, zone []string) Expr {
	if len(zone) > 0 {
		return ExprCall(op, dt, ExprValue(zone[0]))
	}
	return ExprCall(op, dt)
}

func ExprYear(dt Expr, zone ...string) Expr { return zoned(ExprOpYear, dt, zone) }

func ExprMonth(dt Expr, zone ...string) Expr { return zoned(ExprOpMonth, dt, zone) }

func ExprDay(dt Expr, zone ...string) Expr { return zoned(ExprOpDay, dt, zone) }

func ExprHour(dt Expr, zone ...string) Expr { return zoned(ExprOpHour, dt, zone) }

func ExprMinute(dt Expr, zone ...string) Expr { return zoned(ExprOpMinute, dt, zone) }

func ExprWeekday(dt Expr, zone ...string) Expr { return zoned(ExprOpWeekday, dt, zone) }

func ExprDateTrunc(dt Expr, unit string, zone ...string) Expr {
	if len(zone) > 0 {
		return ExprCall(ExprOpDateTrunc, dt, ExprValue(unit), ExprValue(zone[0]))
	}
	return ExprCall(ExprOpDateTrunc, dt, ExprValue(unit))
}

func ExprDateAdd(dt, amount Expr, unit string) Expr {
	return ExprCall(ExprOpDateAdd, dt, amount, ExprValue(unit))
}

func ExprDateDiff(from, to Expr, unit string) Expr {
	return ExprCall(ExprOpDateDiff, from, to, ExprValue(unit))
}

func ExprNow() Expr { return ExprCall(ExprOpNow) }

func ExprSize(x Expr) Expr { return ExprCall(ExprOpSize, x) }

func ExprTypeOf(x Expr) Expr { return ExprCall(ExprOpTypeOf, x) }

func cloneExpr(e *Expr) Expr {
	out := *e
	out.Value = cloneFilterValue(e.Value)
	out.Cond = cloneFilterPtr(e.Cond)
	out.Args = cloneExprs(e.Args)
	return out
}

func cloneExprs(args []Expr) []Expr {
	if args == nil {
		return nil
	}
	out := make([]Expr, len(args))
	for i := range args {
		out[i] = cloneExpr(&args[i])
	}
	return out
}

func cloneExprPtr(e *Expr) *Expr {
	if e == nil {
		return nil
	}
	out := cloneExpr(e)
	return &out
}
