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


def to_filter_value(value: Any) -> Any:
    if value is None:
        return None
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
    norm = op.lower()
    wire = FILTER_OPERATOR_TO_WIRE.get(norm, op)
    if norm in ("in", "notin"):
        if isinstance(value, (list, tuple)):
            items = [to_filter_value(item) for item in value]
        elif value is None:
            items = []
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
    if left.get("op") == op and isinstance(left.get("children"), list):
        return {"op": op, "children": [*left["children"], right]}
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
    if not isinstance(value, Mapping):
        return False
    has_op = False
    for key in value:
        if not isinstance(key, str):
            return False
        lower = key.lower()
        if lower not in _CANONICAL_KEYS:
            return False
        if lower == "op":
            op = value[key]
            if not isinstance(op, str) or op.lower() not in _WIRE_OPERATORS_LOWER:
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
    if key.startswith("$"):
        return _compile_logical(key, value)
    if key.strip() == "" or isinstance(value, list):
        return {key: _normalize(value)}
    if isinstance(value, Mapping):
        entries = list(value.items())
        if not entries:
            return {key: {}}
        if len(entries) == 1:
            op_key, operand = entries[0]
            return _compile_operator(key, str(op_key), operand)
        return {"op": "And", "children": [_compile_operator(key, str(op_key), operand) for op_key, operand in entries]}
    return {"op": "Eq", "field": key, "value": to_filter_value(value)}


def resolve_filter(where: Mapping[str, Any]) -> dict[str, Any]:
    if not isinstance(where, Mapping):
        return where
    if is_canonical_filter(where):
        return {str(k): to_filter_value(v) for k, v in where.items()}
    entries = list(where.items())
    if len(entries) == 1:
        key, value = entries[0]
        return _compile_entry(str(key), value)
    return {"op": "And", "children": [_compile_entry(str(k), v) for k, v in entries]}
