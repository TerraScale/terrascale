from __future__ import annotations

import json
import re
import time
from dataclasses import dataclass
from email.utils import parsedate_to_datetime
from typing import Any

import httpx

REQUEST_ID_HEADER = "x-request-id"
REGION_HEADER = "x-terrascale-region"
FAILOVER_HEADER = "x-terrascale-failover"

MAX_MESSAGE_LENGTH = 500
MAX_RETRY_AFTER_SECONDS = 5.0

NON_RETRYABLE_CODES: frozenset[str] = frozenset(
    {
        "feature_unavailable",
        "billing_not_configured",
        "provider_not_configured",
        "tiering_disabled",
        "query_timeout",
        "transaction_timeout",
    }
)

_TITLE_RE = re.compile(r"<title[^>]*>([^<]*)</title>", re.IGNORECASE)
_CONTROL_RE = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]")


_FALLBACK_CODES: dict[int, str] = {
    400: "bad_request",
    401: "unauthorized",
    402: "plan_limit_exceeded",
    403: "forbidden",
    404: "not_found",
    409: "conflict",
    412: "precondition_failed",
    413: "payload_too_large",
    416: "invalid_range",
    429: "rate_limited",
    503: "service_unavailable",
}

_STATUS_CATEGORIES: dict[int, str] = {
    400: "validation",
    401: "unauthorized",
    402: "plan_limit_exceeded",
    403: "forbidden",
    404: "not_found",
    409: "conflict",
    412: "conflict",
    413: "payload_too_large",
    416: "validation",
    422: "validation",
    429: "rate_limited",
    503: "service_unavailable",
}


def categorize_status(status: int) -> str:
    cat = _STATUS_CATEGORIES.get(status)
    if cat is not None:
        return cat
    return "server" if status >= 500 else "unexpected"


def categorize_error(kind: str, status: int | None) -> str:
    if kind == "http":
        return categorize_status(status or 0)
    return kind


def fallback_code(status: int) -> str:
    code = _FALLBACK_CODES.get(status)
    if code is not None:
        return code
    return "server_error" if status >= 500 else "http_error"


@dataclass(frozen=True, slots=True)
class ApiErrorOperation:
    index: int
    collection: str | None = None
    id: str | None = None


class TerraScaleError(Exception):
    __slots__ = (
        "kind",
        "category",
        "code",
        "message",
        "status",
        "request_id",
        "retry_after_seconds",
        "outcome_unknown",
        "region",
        "failover",
        "retryable",
        "operation",
    )

    def __init__(
        self,
        kind: str,
        code: str,
        message: str,
        *,
        status: int | None = None,
        request_id: str | None = None,
        retry_after_seconds: float | None = None,
        retryable: bool | None = None,
        outcome_unknown: bool = False,
        region: str | None = None,
        failover: tuple[str, ...] | None = None,
        operation: ApiErrorOperation | None = None,
    ) -> None:
        super().__init__(message)
        self.kind = kind
        cat = _STATUS_CATEGORIES.get(status or 0) if kind == "http" else kind
        if cat is None:
            cat = "server" if (status or 0) >= 500 else "unexpected"
        self.category = cat
        self.code = code
        self.message = message
        self.status = status
        self.request_id = request_id
        self.retry_after_seconds = retry_after_seconds
        self.outcome_unknown = outcome_unknown
        self.region = region
        self.failover = failover
        self.operation = operation
        if retryable is None:
            if outcome_unknown or code in NON_RETRYABLE_CODES:
                retryable = False
            elif cat in ("rate_limited", "service_unavailable", "network", "timeout"):
                retryable = True
            elif cat == "server":
                retryable = status in (502, 504)
            else:
                retryable = False
        self.retryable = retryable

    def _default_retryable(self) -> bool:
        if self.outcome_unknown or self.code in NON_RETRYABLE_CODES:
            return False
        if self.category in ("rate_limited", "service_unavailable", "network", "timeout"):
            return True
        if self.category == "server":
            return self.status in (502, 504)
        return False

    def with_retry_info(self, retryable: bool, outcome_unknown: bool) -> TerraScaleError:
        return TerraScaleError(
            self.kind,
            self.code,
            self.message,
            status=self.status,
            request_id=self.request_id,
            retry_after_seconds=self.retry_after_seconds,
            retryable=retryable,
            outcome_unknown=outcome_unknown,
            region=self.region,
            failover=self.failover,
            operation=self.operation,
        )

    def __str__(self) -> str:
        parts = [f"{self.code}: {self.message}"]
        if self.status is not None:
            parts.append(f"(HTTP {self.status})")
        if self.request_id:
            parts.append(f"[requestId={self.request_id}]")
        return " ".join(parts)


def parse_retry_after(raw: str | None) -> float | None:
    if not raw:
        return None
    first = raw[0]
    last = raw[-1]
    trimmed = raw if (" " < first < "\x7f" and " " < last < "\x7f") else raw.strip()
    if not trimmed:
        return None
    if trimmed.isascii() and trimmed.isdigit():
        return float(int(trimmed))
    try:
        dt = parsedate_to_datetime(trimmed)
        delta = dt.timestamp() - time.time()
        return max(0.0, delta)
    except (TypeError, ValueError, OverflowError):
        return None


def parse_failover_regions(raw: str | None) -> tuple[str, ...] | None:
    if not raw:
        return None
    regions = tuple(part.strip() for part in raw.split(",") if part.strip())
    return regions or None


def _pick_string(body: dict[str, Any] | None, *keys: str) -> str | None:
    if body is None:
        return None
    for key in keys:
        value = body.get(key)
        if isinstance(value, str) and value:
            return value
    return None


def _pick_operation(body: dict[str, Any] | None) -> ApiErrorOperation | None:
    raw = body.get("operation") if body is not None else None
    if not isinstance(raw, dict):
        return None
    index = raw.get("index")
    if not isinstance(index, int) or isinstance(index, bool):
        return None
    return ApiErrorOperation(index, _pick_string(raw, "collection"), _pick_string(raw, "id"))


def _plain_message(response: httpx.Response, text: str) -> str | None:
    trimmed = text.strip()
    if not trimmed:
        return None
    content_type = response.headers.get("content-type", "")
    if "html" in content_type.lower() or "xml" in content_type.lower() or trimmed.startswith("<"):
        match = _TITLE_RE.search(trimmed)
        title = " ".join(match.group(1).split()) if match else ""
        summary = title or response.reason_phrase or f"Request failed with status {response.status_code}."
        return f"Upstream returned an HTML error page (HTTP {response.status_code}): {summary[:200]}"
    return _CONTROL_RE.sub("", trimmed)[:MAX_MESSAGE_LENGTH]


def http_error_from_response(response: httpx.Response) -> TerraScaleError:
    text = response.text
    parsed: Any = None
    if text.strip():
        try:
            parsed = json.loads(text)
        except ValueError:
            parsed = None
    outer = parsed if isinstance(parsed, dict) else None
    nested = outer.get("error") if outer is not None else None
    body = nested if isinstance(nested, dict) else outer
    code = _pick_string(body, "code", "error") or fallback_code(response.status_code)
    message = (
        _pick_string(body, "message", "error_description", "detail", "title")
        or (_plain_message(response, text) if body is None else None)
        or (response.reason_phrase or f"Request failed with status {response.status_code}.")
    )
    request_id = _pick_string(body, "requestId") or response.headers.get(REQUEST_ID_HEADER) or None
    region_raw = response.headers.get(REGION_HEADER, "").strip()
    region = region_raw or None
    return TerraScaleError(
        "http",
        code,
        message,
        status=response.status_code,
        request_id=request_id,
        retry_after_seconds=parse_retry_after(response.headers.get("retry-after")),
        region=region,
        failover=parse_failover_regions(response.headers.get(FAILOVER_HEADER)),
        operation=_pick_operation(body),
    )


def judge_retry(
    error: TerraScaleError,
    *,
    idempotent: bool,
    fallback: bool = False,
    never_connected: bool = False,
) -> tuple[bool, bool]:
    if error.kind == "http":
        if error.code in NON_RETRYABLE_CODES:
            return False, False
        if error.status == 429 or error.code in ("queue_moving", "strong_owner_unavailable") or (fallback and idempotent):
            return True, False
        if error.status in (502, 503, 504):
            return (True, False) if idempotent else (False, True)
        return False, False
    if error.kind == "network":
        if error.status is None and never_connected:
            return True, False
        return (True, False) if idempotent else (False, True)
    if error.kind == "timeout":
        if never_connected:
            return True, False
        return (True, False) if idempotent else (False, True)
    return False, False
