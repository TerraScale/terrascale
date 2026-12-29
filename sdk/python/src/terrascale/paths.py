from __future__ import annotations

import re
from collections.abc import Mapping
from urllib.parse import quote, quote_plus

from .errors import TerraScaleError

_CONTROL_SEARCH = re.compile(r"[\x00-\x1f\x7f]").search
_UNRESERVED_FULLMATCH = re.compile(r"[A-Za-z0-9._~-]+").fullmatch
_FORM_SAFE_FULLMATCH = re.compile(r"[A-Za-z0-9*._~-]*").fullmatch
_SURROGATE_SEARCH = re.compile(r"[\ud800-\udfff]").search


def trim_trailing_slashes(value: str) -> str:
    return value.rstrip("/")


def validate_segment(segment: str) -> str:
    if type(segment) is str and segment not in (".", "..") and segment.isascii() and _UNRESERVED_FULLMATCH(segment) is not None:
        return segment
    if not isinstance(segment, str) or not segment:
        raise TerraScaleError("invalid", "validation_error", "Invalid path segment: empty path segments are not allowed.")
    if segment == "." or segment == "..":
        raise TerraScaleError("invalid", "validation_error", f"Invalid path segment {segment!r}: '.' and '..' path segments are not allowed.")
    if "\\" in segment:
        raise TerraScaleError("invalid", "validation_error", f"Invalid path segment {segment!r}: backslashes are not allowed.")
    if _CONTROL_SEARCH(segment) is not None:
        raise TerraScaleError("invalid", "validation_error", f"Invalid path segment {segment!r}: control characters are not allowed.")
    if _SURROGATE_SEARCH(segment) is not None:
        raise TerraScaleError("invalid", "validation_error", f"Invalid path segment {segment!r}: lone surrogates are not allowed.")
    return quote(segment, safe="")


def path_of(*segments: str) -> str:
    return "/" + "/".join([validate_segment(s) for s in segments])


def scoped_path(project_id: str | None, *rest: str) -> str:
    if project_id:
        parts = ["projects", validate_segment(project_id)]
        for s in rest:
            parts.append(validate_segment(s))
        return "/" + "/".join(parts)
    return "/" + "/".join([validate_segment(s) for s in rest])


def append_static(base: str, suffix: str) -> str:
    return f"{base}{suffix}"


def append_segment(base: str, segment: str) -> str:
    return f"{base}/{validate_segment(segment)}"


_SAFE_FORM_CHARS = frozenset("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789*._~-")
_ASCII_FORM_TABLE: dict[int, str] = {
    code: ("+" if code == 32 else (chr(code) if chr(code) in _SAFE_FORM_CHARS else f"%{code:02X}"))
    for code in range(128)
}


def _fast_form_encode(value: str) -> str:
    if value.isascii():
        if _FORM_SAFE_FULLMATCH(value) is not None:
            return value
        return value.translate(_ASCII_FORM_TABLE)
    return quote_plus(value, safe="*._-")


def form_encode(value: str) -> str:
    return _fast_form_encode(value)


def append_query(path: str, query: Mapping[str, str | None] | None) -> str:
    if not query:
        return path
    first: str | None = None
    parts: list[str] | None = None
    for key, value in query.items():
        if value is None:
            continue
        k = key if (key.isascii() and _FORM_SAFE_FULLMATCH(key) is not None) else _fast_form_encode(key)
        v = value if (value.isascii() and _FORM_SAFE_FULLMATCH(value) is not None) else _fast_form_encode(value)
        pair = f"{k}={v}"
        if first is None:
            first = pair
        elif parts is None:
            parts = [first, pair]
        else:
            parts.append(pair)
    if first is None:
        return path
    if parts is None:
        return f"{path}?{first}"
    return f"{path}?{'&'.join(parts)}"
