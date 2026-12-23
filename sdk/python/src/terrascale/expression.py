from __future__ import annotations

from typing import Any

from .filter import expression_value, to_expression


def _call(op: str, *args: Any) -> dict[str, Any]:
    return {"op": op, "args": [to_expression(arg) for arg in args]}


def _zoned(op: str, dt: Any, zone: str | None) -> dict[str, Any]:
    if zone is None:
        return _call(op, dt)
    return _call(op, dt, expression_value(zone))


class Expr:
    @staticmethod
    def field(name: str) -> dict[str, Any]:
        return {"field": name}

    @staticmethod
    def value(value: Any, type: str | None = None) -> dict[str, Any]:
        return expression_value(value, type)

    @staticmethod
    def call(op: str, *args: Any) -> dict[str, Any]:
        return _call(op, *args)

    @staticmethod
    def add(*args: Any) -> dict[str, Any]:
        return _call("Add", *args)

    @staticmethod
    def sub(left: Any, right: Any) -> dict[str, Any]:
        return _call("Sub", left, right)

    @staticmethod
    def mul(*args: Any) -> dict[str, Any]:
        return _call("Mul", *args)

    @staticmethod
    def div(left: Any, right: Any) -> dict[str, Any]:
        return _call("Div", left, right)

    @staticmethod
    def int_div(left: Any, right: Any) -> dict[str, Any]:
        return _call("IntDiv", left, right)

    @staticmethod
    def mod(left: Any, right: Any) -> dict[str, Any]:
        return _call("Mod", left, right)

    @staticmethod
    def neg(arg: Any) -> dict[str, Any]:
        return _call("Neg", arg)

    @staticmethod
    def abs_(arg: Any) -> dict[str, Any]:
        return _call("Abs", arg)

    @staticmethod
    def round_(arg: Any, digits: int | None = None) -> dict[str, Any]:
        if digits is None:
            return _call("Round", arg)
        return _call("Round", arg, expression_value(digits))

    @staticmethod
    def floor(arg: Any) -> dict[str, Any]:
        return _call("Floor", arg)

    @staticmethod
    def ceil(arg: Any) -> dict[str, Any]:
        return _call("Ceil", arg)

    @staticmethod
    def least(*args: Any) -> dict[str, Any]:
        return _call("Least", *args)

    @staticmethod
    def greatest(*args: Any) -> dict[str, Any]:
        return _call("Greatest", *args)

    @staticmethod
    def if_(condition: Any, then: Any, else_: Any) -> dict[str, Any]:
        return _call("If", condition, then, else_)

    @staticmethod
    def coalesce(*args: Any) -> dict[str, Any]:
        return _call("Coalesce", *args)

    @staticmethod
    def concat(*args: Any) -> dict[str, Any]:
        return _call("Concat", *args)

    @staticmethod
    def length(arg: Any) -> dict[str, Any]:
        return _call("Length", arg)

    @staticmethod
    def substring(text: Any, start: Any, length: Any = None) -> dict[str, Any]:
        if length is None:
            return _call("Substring", text, start)
        return _call("Substring", text, start, length)

    @staticmethod
    def trim(arg: Any) -> dict[str, Any]:
        return _call("Trim", arg)

    @staticmethod
    def year(dt: Any, zone: str | None = None) -> dict[str, Any]:
        return _zoned("Year", dt, zone)

    @staticmethod
    def month(dt: Any, zone: str | None = None) -> dict[str, Any]:
        return _zoned("Month", dt, zone)

    @staticmethod
    def day(dt: Any, zone: str | None = None) -> dict[str, Any]:
        return _zoned("Day", dt, zone)

    @staticmethod
    def hour(dt: Any, zone: str | None = None) -> dict[str, Any]:
        return _zoned("Hour", dt, zone)

    @staticmethod
    def minute(dt: Any, zone: str | None = None) -> dict[str, Any]:
        return _zoned("Minute", dt, zone)

    @staticmethod
    def weekday(dt: Any, zone: str | None = None) -> dict[str, Any]:
        return _zoned("Weekday", dt, zone)

    @staticmethod
    def date_trunc(dt: Any, unit: str, zone: str | None = None) -> dict[str, Any]:
        if zone is None:
            return _call("DateTrunc", dt, expression_value(unit))
        return _call("DateTrunc", dt, expression_value(unit), expression_value(zone))

    @staticmethod
    def date_add(dt: Any, amount: Any, unit: str) -> dict[str, Any]:
        return _call("DateAdd", dt, amount, expression_value(unit))

    @staticmethod
    def date_diff(from_: Any, to: Any, unit: str) -> dict[str, Any]:
        return _call("DateDiff", from_, to, expression_value(unit))

    @staticmethod
    def now() -> dict[str, Any]:
        return {"op": "Now", "args": []}

    @staticmethod
    def size(arg: Any) -> dict[str, Any]:
        return _call("Size", arg)

    @staticmethod
    def type_of(arg: Any) -> dict[str, Any]:
        return _call("TypeOf", arg)
