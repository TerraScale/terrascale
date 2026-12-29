package terrascale

import (
	"encoding/json"
	"strconv"
	"strings"
)

type ExprOp string
type ExprValueType = FieldType

const (
	ExprText     ExprValueType = FieldText
	ExprWhole    ExprValueType = FieldWhole
	ExprReal     ExprValueType = FieldReal
	ExprBool     ExprValueType = FieldBool
	ExprDateTime ExprValueType = FieldDateTime
)

type DateTruncUnit string

const (
	DateTruncMinute DateTruncUnit = "minute"
	DateTruncHour   DateTruncUnit = "hour"
	DateTruncDay    DateTruncUnit = "day"
	DateTruncWeek   DateTruncUnit = "week"
	DateTruncMonth  DateTruncUnit = "month"
	DateTruncYear   DateTruncUnit = "year"
)

type DateStepUnit string

const (
	DateStepSecond DateStepUnit = "second"
	DateStepMinute DateStepUnit = "minute"
	DateStepHour   DateStepUnit = "hour"
	DateStepDay    DateStepUnit = "day"
	DateStepWeek   DateStepUnit = "week"
	DateStepMonth  DateStepUnit = "month"
	DateStepYear   DateStepUnit = "year"
)

type JSONTypeName string

const (
	JSONTypeNull   JSONTypeName = "null"
	JSONTypeBool   JSONTypeName = "bool"
	JSONTypeNumber JSONTypeName = "number"
	JSONTypeString JSONTypeName = "string"
	JSONTypeArray  JSONTypeName = "array"
	JSONTypeObject JSONTypeName = "object"
)

const (
	exprMinArgs  = 2
	exprMaxArgs  = 32
	exprRoundMin = 0
	exprRoundMax = 15
)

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

func validateExprMany(op ExprOp, args []Expr) error {
	if len(args) < exprMinArgs || len(args) > exprMaxArgs {
		return validationError(string(op) + " takes " + strconv.Itoa(exprMinArgs) + " to " + strconv.Itoa(exprMaxArgs) + " arguments.")
	}
	return nil
}

func validateExprRoundDigits(digits int) error {
	if digits < exprRoundMin || digits > exprRoundMax {
		return validationError("Round digits must be between " + strconv.Itoa(exprRoundMin) + " and " + strconv.Itoa(exprRoundMax) + ".")
	}
	return nil
}

func validateExprZone(zone string) error {
	if trimJSSpace(zone) == "" {
		return validationError("timezone must not be blank.")
	}
	return nil
}

func validateDateTruncUnit(unit string) error {
	if strings.EqualFold(unit, string(DateStepSecond)) {
		return validationError("DateTrunc takes year, month, week, day, hour or minute.")
	}
	switch DateTruncUnit(strings.ToLower(unit)) {
	case DateTruncMinute, DateTruncHour, DateTruncDay, DateTruncWeek, DateTruncMonth, DateTruncYear:
		return nil
	}
	return validationError("DateTrunc takes year, month, week, day, hour or minute.")
}

func validateDateStepUnit(unit string) error {
	switch DateStepUnit(strings.ToLower(unit)) {
	case DateStepSecond, DateStepMinute, DateStepHour, DateStepDay, DateStepWeek, DateStepMonth, DateStepYear:
		return nil
	}
	return validationError("date unit must be second, minute, hour, day, week, month or year.")
}

func exprLiteralInt(e *Expr) (int, bool) {
	if e == nil || e.Cond != nil || e.Op != "" || (!e.HasValue && e.Value == nil) {
		return 0, false
	}
	switch v := e.Value.(type) {
	case int:
		return v, true
	case int8:
		return int(v), true
	case int16:
		return int(v), true
	case int32:
		return int(v), true
	case int64:
		return int(v), true
	case float64:
		if float64(int(v)) == v {
			return int(v), true
		}
	case json.Number:
		if n, err := strconv.Atoi(string(v)); err == nil {
			return n, true
		}
	}
	return 0, false
}

func exprLiteralString(e *Expr) (string, bool) {
	if e == nil || e.Cond != nil || e.Op != "" || (!e.HasValue && e.Value == nil) {
		return "", false
	}
	s, ok := e.Value.(string)
	return s, ok
}

func validateFilterExprs(n *FilterNode) error {
	if n == nil {
		return nil
	}
	if n.invalidErr != nil {
		return n.invalidErr
	}
	for i := range n.Args {
		if err := n.Args[i].Validate(); err != nil {
			return err
		}
	}
	for i := range n.Children {
		if err := validateFilterExprs(&n.Children[i]); err != nil {
			return err
		}
	}
	return validateFilterExprs(n.RelationFilter)
}

func (e Expr) Validate() error {
	switch {
	case e.Cond != nil:
		return validateFilterExprs(e.Cond)
	case e.Op != "":
		for i := range e.Args {
			if err := e.Args[i].Validate(); err != nil {
				return err
			}
		}
		switch e.Op {
		case ExprOpAdd, ExprOpMul, ExprOpLeast, ExprOpGreatest, ExprOpCoalesce, ExprOpConcat:
			return validateExprMany(e.Op, e.Args)
		case ExprOpRound:
			if len(e.Args) == 2 {
				if digits, ok := exprLiteralInt(&e.Args[1]); ok {
					return validateExprRoundDigits(digits)
				}
			}
		case ExprOpYear, ExprOpMonth, ExprOpDay, ExprOpHour, ExprOpMinute, ExprOpWeekday:
			if len(e.Args) == 2 {
				if zone, ok := exprLiteralString(&e.Args[1]); ok {
					return validateExprZone(zone)
				}
			}
		case ExprOpDateTrunc:
			if len(e.Args) >= 2 {
				if unit, ok := exprLiteralString(&e.Args[1]); ok {
					if err := validateDateTruncUnit(unit); err != nil {
						return err
					}
				}
			}
			if len(e.Args) == 3 {
				if zone, ok := exprLiteralString(&e.Args[2]); ok {
					return validateExprZone(zone)
				}
			}
		case ExprOpDateAdd, ExprOpDateDiff:
			if len(e.Args) == 3 {
				if unit, ok := exprLiteralString(&e.Args[2]); ok {
					return validateDateStepUnit(unit)
				}
			}
		}
		return nil
	case e.HasValue || e.Value != nil:
		return nil
	case e.Field != "":
		return nil
	}
	return validationError("expression must have a field, value, op, or condition.")
}
