from __future__ import annotations

import re
from collections.abc import Mapping
from urllib.parse import quote, quote_plus

from .errors import TerraScaleError

_CONTROL_RE = re.compile(r"[\x00-\x1f\x7f]")
_FORM_SAFE_RE = re.compile(r"^[A-Za-z0-9*._-]*$")


def trim_trailing_slashes(value: str) -> str:
    return value.rstrip("/")


def validate_segment(segment: str) -> str:
    if not isinstance(segment, str) or segment == "":
        raise TerraScaleError("invalid", "validation_error", "Invalid path segment: empty path segments are not allowed.")
    if segment in (".", ".."):
        raise TerraScaleError("invalid", "validation_error", f"Invalid path segment {segment!r}: '.' and '..' path segments are not allowed.")
    if "\\" in segment:
        raise TerraScaleError("invalid", "validation_error", f"Invalid path segment {segment!r}: backslashes are not allowed.")
    if _CONTROL_RE.search(segment):
        raise TerraScaleError("invalid", "validation_error", f"Invalid path segment {segment!r}: control characters are not allowed.")
    for ch in segment:
        code = ord(ch)
        if 0xD800 <= code <= 0xDFFF:
            raise TerraScaleError("invalid", "validation_error", f"Invalid path segment {segment!r}: lone surrogates are not allowed.")
    return quote(segment, safe="")


def path_of(*segments: str) -> str:
    return "/" + "/".join(validate_segment(segment) for segment in segments)


def scoped_path(project_id: str | None, *rest: str) -> str:
    if project_id:
        return path_of("projects", project_id, *rest)
    return path_of(*rest)


def append_static(base: str, suffix: str) -> str:
    return f"{base}{suffix}"


def append_segment(base: str, segment: str) -> str:
    return f"{base}/{validate_segment(segment)}"


def form_encode(value: str) -> str:
    if _FORM_SAFE_RE.match(value):
        return value
    return quote_plus(value, safe="*._-")


def append_query(path: str, query: Mapping[str, str | None] | None) -> str:
    if not query:
        return path
    parts: list[str] = []
    for key, value in query.items():
        if value is None:
            continue
        parts.append(f"{form_encode(key)}={form_encode(value)}")
    if not parts:
        return path
    return f"{path}?{'&'.join(parts)}"
