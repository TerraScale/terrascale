from __future__ import annotations

import json
import math
from collections.abc import Mapping, Sequence
from typing import Any

from .errors import TerraScaleError
from .filter import (
    AGGREGATE_FUNCTION_TO_WIRE,
    SORT_DIRECTION_TO_WIRE,
    resolve_filter,
    to_expression,
    to_filter_value,
)
from .paths import append_query

MAX_GET_QUERY_LENGTH = 2048
DEFAULT_QUERY_LIMIT = 50
DEFAULT_SEARCH_LIMIT = 20

_CANONICAL_DUMPS = json.JSONEncoder(sort_keys=True, separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode


def _all_str_keys_plain(value: Any) -> bool:
    t = type(value)
    if t is dict:
        for k, v in value.items():
            if type(k) is not str:
                return False
            vt = type(v)
            if vt is str or vt is int or vt is bool or v is None:
                continue
            if vt is float:
                if not math.isfinite(v):
                    return False
                continue
            if not _all_str_keys_plain(v):
                return False
        return True
    if t is list or t is tuple:
        for item in value:
            it = type(item)
            if it is str or it is int or it is bool or item is None:
                continue
            if it is float:
                if not math.isfinite(item):
                    return False
                continue
            if not _all_str_keys_plain(item):
                return False
        return True
    if t is str or t is int or t is bool or value is None:
        return True
    if t is float:
        return math.isfinite(value)
    return False


def _sanitize_json(value: Any, seen: set[int]) -> Any:
    if value is None:
        return None
    t = type(value)
    if t is str or t is int or t is bool:
        return value
    if t is float:
        return value if math.isfinite(value) else None
    if isinstance(value, (bool, str, int)):
        return value
    if isinstance(value, float):
        return value if math.isfinite(value) else None
    obj_id = id(value)
    if obj_id in seen:
        raise ValueError("circular reference")
    seen.add(obj_id)
    try:
        if isinstance(value, (list, tuple)):
            return [_sanitize_json(item, seen) for item in value]
        if isinstance(value, Mapping):
            result: dict[str, Any] = {}
            for key in sorted(value.keys(), key=str):
                result[str(key)] = _sanitize_json(value[key], seen)
            return result
        converted = to_filter_value(value)
        if converted is not value:
            return _sanitize_json(converted, seen)
        raise TypeError("unsupported value")
    finally:
        seen.discard(obj_id)


def canonical_json(value: Any) -> str | None:
    try:
        if _all_str_keys_plain(value):
            return _CANONICAL_DUMPS(value)
        return _CANONICAL_DUMPS(_sanitize_json(value, set()))
    except (TypeError, ValueError, RecursionError):
        return None


def _is_simple_token(value: str) -> bool:
    return isinstance(value, str) and len(value) > 0 and value.strip() == value and "," not in value


def _encode_includes(includes: Sequence[Mapping[str, Any]] | None) -> tuple[bool, str | None]:
    if not includes:
        return True, None
    names: list[str] = []
    for spec in includes:
        relation = spec.get("relation")
        if (
            not isinstance(relation, str)
            or not _is_simple_token(relation)
            or spec.get("as") is not None
            or spec.get("where") is not None
            or (spec.get("sort") and len(spec["sort"]) > 0)
            or spec.get("limit") is not None
            or (spec.get("include") and len(spec["include"]) > 0)
        ):
            return False, None
        names.append(relation)
    return True, ",".join(names)


def _encode_sorts(sorts: Sequence[Mapping[str, Any]] | None) -> tuple[bool, str | None]:
    if not sorts:
        return True, None
    entries: list[str] = []
    for spec in sorts:
        field = spec.get("field")
        direction = spec.get("direction", "Asc")
        if (
            not isinstance(field, str)
            or not _is_simple_token(field)
            or field.startswith(("-", "+"))
            or direction not in ("Asc", "Desc")
        ):
            return False, None
        entries.append(f"-{field}" if direction == "Desc" else field)
    return True, ",".join(entries)


def _encode_select(select: Sequence[str] | None) -> tuple[bool, str | None]:
    if not select:
        return True, None
    for field in select:
        if not isinstance(field, str) or not _is_simple_token(field):
            return False, None
    return True, ",".join(select)


def _fits_get_limit(params: Mapping[str, str | None]) -> bool:
    raw_len = 0
    all_ascii = True
    for k, v in params.items():
        if v is None:
            continue
        raw_len += len(k) + len(v) + 2
        if all_ascii and (not k.isascii() or not v.isascii()):
            all_ascii = False
    if raw_len == 0:
        return True
    if all_ascii and raw_len * 3 <= MAX_GET_QUERY_LENGTH:
        return True
    encoded = append_query("", params)
    return len(encoded) == 0 or (len(encoded) - 1) <= MAX_GET_QUERY_LENGTH


def _is_strict_int(value: Any) -> bool:
    return type(value) is int or (isinstance(value, int) and not isinstance(value, bool))


def try_query_get_params(request: Mapping[str, Any]) -> dict[str, str | None] | None:
    inc_ok, include = _encode_includes(request.get("include"))
    if not inc_ok:
        return None
    sort_ok, sort = _encode_sorts(request.get("sort"))
    if not sort_ok:
        return None
    sel_ok, select = _encode_select(request.get("select"))
    if not sel_ok:
        return None
    raw_limit = request.get("limit")
    if raw_limit is not None and not _is_strict_int(raw_limit):
        return None
    raw_offset = request.get("offset")
    if raw_offset is not None and not _is_strict_int(raw_offset):
        return None
    where_val = request.get("where")
    where_param: str | None = None
    if where_val is not None:
        serialized = canonical_json(where_val)
        if serialized is None:
            return None
        where_param = serialized
    params: dict[str, str | None] = {}
    raw_cursor = request.get("cursor")
    if isinstance(raw_cursor, str) and raw_cursor != "":
        params["cursor"] = raw_cursor
    if include is not None:
        params["include"] = include
    if request.get("includeTotal") is False:
        params["includeTotal"] = "false"
    if raw_limit is not None and raw_limit != DEFAULT_QUERY_LIMIT:
        params["limit"] = str(raw_limit)
    if raw_offset is not None and raw_offset != 0:
        params["offset"] = str(raw_offset)
    if select is not None:
        params["select"] = select
    if sort is not None:
        params["sort"] = sort
    if where_param is not None:
        params["where"] = where_param
    return params if _fits_get_limit(params) else None


def try_search_get_params(request: Mapping[str, Any]) -> dict[str, str | None] | None:
    if request.get("vector") is not None:
        return None
    lang_ok, languages = _encode_select(request.get("languages"))
    if not lang_ok:
        return None
    inc_ok, include = _encode_includes(request.get("include"))
    if not inc_ok:
        return None
    sel_ok, select = _encode_select(request.get("select"))
    if not sel_ok:
        return None
    raw_limit = request.get("limit")
    if raw_limit is not None and not _is_strict_int(raw_limit):
        return None
    raw_offset = request.get("offset")
    if raw_offset is not None and not _is_strict_int(raw_offset):
        return None
    where_val = request.get("where")
    where_param: str | None = None
    if where_val is not None:
        serialized = canonical_json(where_val)
        if serialized is None:
            return None
        where_param = serialized
    params: dict[str, str | None] = {}
    if request.get("idsOnly") is True:
        params["idsOnly"] = "true"
    if include is not None:
        params["include"] = include
    if request.get("includeTotal") is False:
        params["includeTotal"] = "false"
    if languages is not None:
        params["languages"] = languages
    if raw_limit is not None and raw_limit != DEFAULT_SEARCH_LIMIT:
        params["limit"] = str(raw_limit)
    match = request.get("match")
    if match is not None and match != "all":
        params["match"] = str(match)
    if raw_offset is not None and raw_offset != 0:
        params["offset"] = str(raw_offset)
    params["q"] = str(request.get("query", ""))
    if request.get("scores") is True:
        params["scores"] = "true"
    if select is not None:
        params["select"] = select
    if where_param is not None:
        params["where"] = where_param
    return params if _fits_get_limit(params) else None


def try_count_get_params(where: Mapping[str, Any] | None) -> dict[str, str | None] | None:
    if where is None:
        return {}
    serialized = canonical_json(where)
    if serialized is None:
        return None
    params: dict[str, str | None] = {"where": serialized}
    return params if _fits_get_limit(params) else None


def to_sort_spec(spec: str | Mapping[str, Any]) -> dict[str, Any]:
    if isinstance(spec, str):
        text = spec.strip()
        if text.startswith("-"):
            return {"field": text[1:], "direction": "Desc"}
        return {"field": text.removeprefix("+"), "direction": "Asc"}
    raw_dir = str(spec.get("direction", "asc")).lower()
    direction = SORT_DIRECTION_TO_WIRE.get(raw_dir, "Asc")
    if spec.get("field") is None and isinstance(spec.get("expr"), Mapping):
        return {"expr": to_expression(spec["expr"]), "direction": direction}
    field = str(spec["field"])
    return {"field": field, "direction": direction}


def to_select_entry(entry: str | Mapping[str, Any]) -> str | dict[str, Any]:
    if isinstance(entry, str):
        return entry
    return {"as": str(entry["as"]), "expr": to_expression(entry["expr"])}


def to_select_entries(select: Sequence[str | Mapping[str, Any]]) -> list[str | dict[str, Any]]:
    return [to_select_entry(entry) for entry in select]


def to_sort_specs(sort: str | Mapping[str, Any] | Sequence[str | Mapping[str, Any]] | None) -> list[dict[str, Any]] | None:
    if sort is None:
        return None
    if isinstance(sort, (str, Mapping)):
        return [to_sort_spec(sort)]
    return [to_sort_spec(item) for item in sort]


def to_include_spec(include: str | Mapping[str, Any]) -> dict[str, Any]:
    if isinstance(include, str):
        return {"relation": include}
    out: dict[str, Any] = {"relation": str(include["relation"])}
    if include.get("as") is not None:
        out["as"] = str(include["as"])
    if include.get("where") is not None:
        out["where"] = resolve_filter(include["where"])
    if include.get("sort") is not None:
        out["sort"] = to_sort_specs(include["sort"])
    if include.get("limit") is not None:
        out["limit"] = int(include["limit"])
    if include.get("include") is not None:
        out["include"] = [to_include_spec(child) for child in include["include"]]
    return out


AGGREGATE_NUMBERS_IGNORED = "The server ignored numbers: Text, so whole results could be rounded. Every server must run a version that supports it."
AGGREGATE_EXPLAIN_IGNORED = "The server ignored explain: true. Every server must run a version that supports it."


def check_aggregate_answer(request: Mapping[str, Any], raw: Any) -> Any:
    answer = raw if isinstance(raw, Mapping) else {}
    if request.get("numbers") == "Text" and answer.get("numbers") != "Text":
        raise TerraScaleError("parse", "aggregate_option_ignored", AGGREGATE_NUMBERS_IGNORED)
    if request.get("explain") is True and not isinstance(answer.get("plan"), Mapping):
        raise TerraScaleError("parse", "aggregate_option_ignored", AGGREGATE_EXPLAIN_IGNORED)
    return raw


def to_aggregate_request(
    *,
    where: Mapping[str, Any] | None = None,
    group_by: Sequence[str | Mapping[str, Any]] | None = None,
    metrics: Sequence[Mapping[str, Any]] | None = None,
    explain: bool = False,
    numbers: str | None = None,
    having: Mapping[str, Any] | None = None,
    sort: str | Mapping[str, Any] | Sequence[str | Mapping[str, Any]] | None = None,
    limit: int | None = None,
    cursor: str | None = None,
) -> dict[str, Any]:
    out: dict[str, Any] = {}
    if where is not None:
        out["where"] = resolve_filter(where)
    if group_by is not None:
        out["groupBy"] = to_select_entries(group_by)
    if having is not None:
        out["having"] = resolve_filter(having)
    sort_specs = to_sort_specs(sort)
    if sort_specs:
        out["sort"] = sort_specs
    if limit is not None:
        out["limit"] = limit
    if cursor:
        out["cursor"] = cursor
    if explain:
        out["explain"] = True
    if numbers is not None:
        out["numbers"] = {"json": "Json", "text": "Text"}.get(numbers.lower(), numbers)
    if metrics is not None:
        encoded: list[dict[str, Any]] = []
        for metric in metrics:
            fn_raw = str(metric["function"]).lower()
            entry: dict[str, Any] = {
                "as": str(metric["as"]),
                "function": AGGREGATE_FUNCTION_TO_WIRE.get(fn_raw, str(metric["function"])),
            }
            if metric.get("field") is not None:
                entry["field"] = str(metric["field"])
            if metric.get("expr") is not None:
                entry["expr"] = to_expression(metric["expr"])
            encoded.append(entry)
        out["metrics"] = encoded
    return out
