from __future__ import annotations

from collections.abc import Mapping, Sequence
from datetime import datetime, timezone
from typing import Any

COLLECTION_MODE_TO_WIRE: dict[str, str] = {
    "schemaless": "Schemaless",
    "schema": "Schema",
    "hybrid": "Hybrid",
}

FIELD_TYPE_TO_WIRE: dict[str, str] = {
    "text": "Text",
    "whole": "Whole",
    "real": "Real",
    "bool": "Bool",
    "datetime": "DateTime",
    "json": "Json",
    "ref": "Ref",
}

ON_DELETE_TO_WIRE: dict[str, str] = {
    "restrict": "Restrict",
    "cascade": "Cascade",
    "setnull": "SetNull",
}

SORT_DIRECTION_TO_WIRE: dict[str, str] = {
    "asc": "Asc",
    "desc": "Desc",
}

AGGREGATE_FUNCTION_TO_WIRE: dict[str, str] = {
    "count": "Count",
    "sum": "Sum",
    "avg": "Avg",
    "min": "Min",
    "max": "Max",
}

TRANSACTION_OP_TO_WIRE: dict[str, str] = {
    "create": "Create",
    "update": "Update",
    "upsert": "Upsert",
    "delete": "Delete",
    "enqueue": "Enqueue",
    "publish": "Publish",
    "ack": "Ack",
    "check": "Check",
}

FILTER_OPERATOR_TO_WIRE: dict[str, str] = {
    "eq": "Eq",
    "neq": "Neq",
    "gt": "Gt",
    "gte": "Gte",
    "lt": "Lt",
    "lte": "Lte",
    "in": "In",
    "contains": "Contains",
    "startswith": "StartsWith",
    "endswith": "EndsWith",
    "isnull": "IsNull",
    "notin": "NotIn",
    "icontains": "IContains",
    "arraycontains": "ArrayContains",
    "exists": "Exists",
    "and": "And",
    "or": "Or",
    "not": "Not",
    "relation": "Relation",
    "between": "Between",
    "isempty": "IsEmpty",
}

EXPRESSION_TYPE_TO_WIRE: dict[str, str] = {
    "text": "Text",
    "whole": "Whole",
    "real": "Real",
    "bool": "Bool",
    "datetime": "DateTime",
}

_CANONICAL_KEYS: frozenset[str] = frozenset(
    {"op", "field", "fields", "value", "children", "relationname", "relationfilter", "args"}
)

_WIRE_OPERATORS_LOWER: frozenset[str] = frozenset(v.lower() for v in FILTER_OPERATOR_TO_WIRE.values())

_SHORTHAND_OPERATORS: dict[str, str] = {
    "eq": "eq",
    "neq": "neq",
    "gt": "gt",
    "gte": "gte",
    "lt": "lt",
    "lte": "lte",
    "in": "in",
    "notin": "notin",
    "contains": "contains",
    "icontains": "icontains",
    "startswith": "startswith",
    "endswith": "endswith",
    "arraycontains": "arraycontains",
    "isnull": "isnull",
    "exists": "exists",
}


_SIMPLE_COMPARISON_WIRE: dict[str, str] = {
    "eq": "Eq",
    "neq": "Neq",
    "gt": "Gt",
    "gte": "Gte",
    "lt": "Lt",
    "lte": "Lte",
    "contains": "Contains",
    "icontains": "IContains",
    "iContains": "IContains",
    "startswith": "StartsWith",
    "startsWith": "StartsWith",
    "endswith": "EndsWith",
    "endsWith": "EndsWith",
    "arraycontains": "ArrayContains",
    "arrayContains": "ArrayContains",
}


def to_filter_value(value: Any) -> Any:
    if value is None:
        return None
    t = type(value)
    if t is str or t is int or t is float or t is bool:
        return value
    if t is list or t is tuple:
        return [to_filter_value(item) for item in value]
    if t is dict:
        return {k: to_filter_value(v) for k, v in value.items()}
    if isinstance(value, datetime):
        if value.tzinfo is None:
            return value.replace(tzinfo=timezone.utc).isoformat().replace("+00:00", "Z")
        return value.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")
    if isinstance(value, (list, tuple)):
        return [to_filter_value(item) for item in value]
    if isinstance(value, dict):
        return {k: to_filter_value(v) for k, v in value.items()}
    return value


def expression_value(value: Any, type: str | None = None) -> dict[str, Any]:
    node: dict[str, Any] = {"value": to_filter_value(value)}
    if type is not None:
        node["type"] = EXPRESSION_TYPE_TO_WIRE.get(type.lower(), type)
    elif isinstance(value, datetime):
        node["type"] = "DateTime"
    return node


def to_expression(value: Any) -> dict[str, Any]:
    if isinstance(value, Mapping):
        return {str(k): to_filter_value(v) for k, v in value.items()}
    return expression_value(value)


def _operand(value: str | Mapping[str, Any]) -> dict[str, Any]:
    if isinstance(value, str):
        return {"field": value}
    return to_expression(value)


def _require_expression(op: str, operands: Sequence[Any]) -> None:
    if not any(isinstance(operand, Mapping) for operand in operands):
        raise TypeError(
            f"{op} needs at least one expression operand; plain strings are text literals. "
            "Use Expr.field(name) for a field, or Filter.compare_fields to compare two fields."
        )


def _groups(op: str, fields: Sequence[str], groups: Sequence[Sequence[Any]]) -> dict[str, Any]:
    names = [str(field) for field in fields]
    if not names:
        raise ValueError("At least one field is required.")
    tuples: list[list[Any]] = []
    for group in groups:
        values = [to_filter_value(item) for item in group]
        if len(values) != len(names):
            raise ValueError("Each group needs one value per field.")
        tuples.append(values)
    return {"op": op, "fields": names, "value": tuples}


def comparison(field: str, op: str, value: Any = None) -> dict[str, Any]:
    simple = _SIMPLE_COMPARISON_WIRE.get(op)
    if simple is not None:
        if value is None:
            return {"op": simple, "field": field, "value": None}
        t = type(value)
        if t is str or t is int or t is float or t is bool:
            return {"op": simple, "field": field, "value": value}
        return {"op": simple, "field": field, "value": to_filter_value(value)}
    norm = op.lower()
    wire = FILTER_OPERATOR_TO_WIRE.get(norm, op)
    if norm == "in" or norm == "notin":
        t = type(value)
        if t is list or t is tuple:
            items = [to_filter_value(item) for item in value]
        elif value is None:
            items = []
        elif isinstance(value, (list, tuple)):
            items = [to_filter_value(item) for item in value]
        else:
            items = [to_filter_value(value)]
        return {"op": wire, "field": field, "value": items}
    if norm == "isnull":
        if value is False:
            return {"op": "IsNull", "field": field, "value": False}
        return {"op": "IsNull", "field": field}
    if norm == "exists":
        return {"op": "Exists", "field": field, "value": value is not False}
    if norm == "isempty":
        return {"op": "IsEmpty", "field": field}
    return {"op": wire, "field": field, "value": to_filter_value(value)}


def combine(op: str, left: dict[str, Any] | None, right: dict[str, Any]) -> dict[str, Any]:
    if left is None:
        return right
    children = left.get("children")
    if left.get("op") == op and type(children) is list:
        merged = list(children)
        merged.append(right)
        return {"op": op, "children": merged}
    return {"op": op, "children": [left, right]}


class Filter:
    @staticmethod
    def eq(field: str, value: Any) -> dict[str, Any]:
        return comparison(field, "eq", value)

    @staticmethod
    def neq(field: str, value: Any) -> dict[str, Any]:
        return comparison(field, "neq", value)

    @staticmethod
    def gt(field: str, value: Any) -> dict[str, Any]:
        return comparison(field, "gt", value)

    @staticmethod
    def gte(field: str, value: Any) -> dict[str, Any]:
        return comparison(field, "gte", value)

    @staticmethod
    def lt(field: str, value: Any) -> dict[str, Any]:
        return comparison(field, "lt", value)

    @staticmethod
    def lte(field: str, value: Any) -> dict[str, Any]:
        return comparison(field, "lte", value)

    @staticmethod
    def in_(field: str, values: Sequence[Any]) -> dict[str, Any]:
        return comparison(field, "in", list(values))

    @staticmethod
    def not_in(field: str, values: Sequence[Any]) -> dict[str, Any]:
        return comparison(field, "notIn", list(values))

    @staticmethod
    def in_groups(fields: Sequence[str], groups: Sequence[Sequence[Any]]) -> dict[str, Any]:
        return _groups("In", fields, groups)

    @staticmethod
    def not_in_groups(fields: Sequence[str], groups: Sequence[Sequence[Any]]) -> dict[str, Any]:
        return _groups("NotIn", fields, groups)

    @staticmethod
    def contains(field: str, value: str) -> dict[str, Any]:
        return comparison(field, "contains", value)

    @staticmethod
    def icontains(field: str, value: str) -> dict[str, Any]:
        return comparison(field, "iContains", value)

    @staticmethod
    def starts_with(field: str, value: str) -> dict[str, Any]:
        return comparison(field, "startsWith", value)

    @staticmethod
    def ends_with(field: str, value: str) -> dict[str, Any]:
        return comparison(field, "endsWith", value)

    @staticmethod
    def array_contains(field: str, value: Any) -> dict[str, Any]:
        return comparison(field, "arrayContains", value)

    @staticmethod
    def is_null(field: str) -> dict[str, Any]:
        return comparison(field, "isNull", True)

    @staticmethod
    def is_not_null(field: str) -> dict[str, Any]:
        return comparison(field, "isNull", False)

    @staticmethod
    def exists(field: str, present: bool = True) -> dict[str, Any]:
        return comparison(field, "exists", present)

    @staticmethod
    def between(field: str, low: Any, high: Any) -> dict[str, Any]:
        return comparison(field, "between", [low, high])

    @staticmethod
    def is_empty(field: str) -> dict[str, Any]:
        return comparison(field, "isEmpty")

    @staticmethod
    def compare(op: str, left: Any, right: Any) -> dict[str, Any]:
        _require_expression(op, (left, right))
        return Filter.call(op, left, right)

    @staticmethod
    def compare_fields(op: str, left: str, right: str) -> dict[str, Any]:
        return Filter.call(op, {"field": left}, {"field": right})

    @staticmethod
    def call(op: str, *args: Any) -> dict[str, Any]:
        wire = FILTER_OPERATOR_TO_WIRE.get(op.lower(), op)
        return {"op": wire, "args": [to_expression(arg) for arg in args]}

    @staticmethod
    def between_expr(target: Any, low: Any, high: Any) -> dict[str, Any]:
        _require_expression("between", (target, low, high))
        return Filter.call("between", target, low, high)

    @staticmethod
    def is_json_null(target: str | Mapping[str, Any]) -> dict[str, Any]:
        return Filter.call("eq", {"op": "TypeOf", "args": [_operand(target)]}, "null")

    @staticmethod
    def is_missing(target: str | Mapping[str, Any]) -> dict[str, Any]:
        return Filter.call("eq", {"op": "TypeOf", "args": [_operand(target)]}, "missing")

    @staticmethod
    def and_(*nodes: Mapping[str, Any]) -> dict[str, Any]:
        return {"op": "And", "children": [resolve_filter(node) for node in nodes]}

    @staticmethod
    def or_(*nodes: Mapping[str, Any]) -> dict[str, Any]:
        return {"op": "Or", "children": [resolve_filter(node) for node in nodes]}

    @staticmethod
    def not_(node: Mapping[str, Any]) -> dict[str, Any]:
        return {"op": "Not", "children": [resolve_filter(node)]}

    @staticmethod
    def relation(name: str, where: Mapping[str, Any] | None = None) -> dict[str, Any]:
        if where is None:
            return {"op": "Relation", "relationName": name}
        return {"op": "Relation", "relationName": name, "relationFilter": resolve_filter(where)}


def is_canonical_filter(value: Any) -> bool:
    if type(value) is not dict and not isinstance(value, Mapping):
        return False
    op_val = value.get("op")
    if op_val is None and "Op" not in value:
        has_op = False
        for key in value:
            if type(key) is not str:
                return False
            lower = key.lower()
            if lower not in _CANONICAL_KEYS:
                return False
            if lower == "op":
                op = value[key]
                if type(op) is not str or op.lower() not in _WIRE_OPERATORS_LOWER:
                    return False
                has_op = True
        return has_op
    if type(op_val) is str and op_val.lower() in _WIRE_OPERATORS_LOWER:
        for key in value:
            if type(key) is not str:
                return False
            if key not in _CANONICAL_KEYS and key.lower() not in _CANONICAL_KEYS:
                return False
        return True
    has_op = False
    for key in value:
        if type(key) is not str:
            return False
        lower = key.lower()
        if lower not in _CANONICAL_KEYS:
            return False
        if lower == "op":
            op = value[key]
            if type(op) is not str or op.lower() not in _WIRE_OPERATORS_LOWER:
                return False
            has_op = True
    return has_op


def _normalize(value: Any) -> Any:
    if isinstance(value, datetime):
        return to_filter_value(value)
    if isinstance(value, list):
        return [_normalize(item) for item in value]
    if isinstance(value, Mapping):
        return {k: _normalize(v) for k, v in value.items() if v is not None}
    return value


def _compile_operator(field: str, key: str, value: Any) -> dict[str, Any]:
    name = (key.removeprefix("$")).lower()
    if name == "relation":
        if value is True or value is None:
            return {"op": "Relation", "relationName": field}
        if isinstance(value, Mapping):
            return {"op": "Relation", "relationName": field, "relationFilter": resolve_filter(value)}
        return {field: {key: _normalize(value)}}
    op = _SHORTHAND_OPERATORS.get(name)
    if op is None:
        return {field: {key: _normalize(value)}}
    if op in ("in", "notin"):
        return comparison(field, op, value)
    if op == "isnull":
        return comparison(field, "isnull", value is not False)
    if op == "exists":
        return comparison(field, "exists", value is not False)
    return comparison(field, op, value)


def _compile_logical(key: str, value: Any) -> dict[str, Any]:
    lower = key.lower()
    if lower in ("$and", "$or"):
        if isinstance(value, list) and all(isinstance(item, Mapping) for item in value):
            return {
                "op": "And" if lower == "$and" else "Or",
                "children": [resolve_filter(item) for item in value],
            }
        return {key: _normalize(value)}
    if lower == "$not":
        if isinstance(value, Mapping):
            return {"op": "Not", "children": [resolve_filter(value)]}
        return {key: _normalize(value)}
    if lower == "$relation":
        if isinstance(value, Mapping) and isinstance(value.get("name"), str) and value["name"].strip():
            where = value.get("where")
            if where is None:
                return {"op": "Relation", "relationName": value["name"]}
            if isinstance(where, Mapping):
                return {"op": "Relation", "relationName": value["name"], "relationFilter": resolve_filter(where)}
        return {key: _normalize(value)}
    return {key: _normalize(value)}


def _compile_entry(key: str, value: Any) -> dict[str, Any]:
    if key and key[0] == "$":
        return _compile_logical(key, value)
    vt = type(value)
    if vt is str or vt is int or vt is float or vt is bool or value is None:
        if key.strip() == "":
            return {key: value}
        return {"op": "Eq", "field": key, "value": value}
    if key.strip() == "" or vt is list or isinstance(value, list):
        return {key: _normalize(value)}
    if vt is dict or isinstance(value, Mapping):
        n = len(value)
        if n == 0:
            return {key: {}}
        if n == 1:
            op_key, operand = next(iter(value.items()))
            return _compile_operator(key, op_key if type(op_key) is str else str(op_key), operand)
        return {"op": "And", "children": [_compile_operator(key, k if type(k) is str else str(k), v) for k, v in value.items()]}
    return {"op": "Eq", "field": key, "value": to_filter_value(value)}


def resolve_filter(where: Mapping[str, Any]) -> dict[str, Any]:
    if type(where) is not dict and not isinstance(where, Mapping):
        return where
    if is_canonical_filter(where):
        return {k if type(k) is str else str(k): to_filter_value(v) for k, v in where.items()}
    n = len(where)
    if n == 1:
        key, value = next(iter(where.items()))
        return _compile_entry(key if type(key) is str else str(key), value)
    return {"op": "And", "children": [_compile_entry(k if type(k) is str else str(k), v) for k, v in where.items()]}
