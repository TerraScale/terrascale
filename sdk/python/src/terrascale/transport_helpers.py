from __future__ import annotations

import asyncio
import json
import random
import re
from collections.abc import Mapping
from dataclasses import dataclass
from typing import Any
from urllib.parse import urlparse

import httpx

from .cache import DEFAULT_BOOKMARK_TTL_SECONDS
from .direct_http import AsyncConnections, SyncConnections, encode_request, open_connections
from .errors import MAX_RETRY_AFTER_SECONDS, TerraScaleError
from .paths import trim_trailing_slashes

DEFAULT_TIMEOUT_SECONDS = 30.0
DEFAULT_MAX_ATTEMPTS = 3
_BASE_DELAY_SECONDS = 0.1
_MAX_DELAY_SECONDS = 2.0
STREAM_READ_TIMEOUT_SECONDS = 60.0

_HEADER_NAME_MATCH = re.compile(r"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$").match
_BAD_HEADER_VALUE_SEARCH = re.compile(r"[^\t\x20-\x7e\x80-\xff]").search
_UNSAFE_METHODS: frozenset[str] = frozenset({"POST", "PUT", "PATCH", "DELETE"})
_BODY_METHODS: frozenset[str] = frozenset({"POST", "PUT", "PATCH"})
_MANAGED_HEADERS: frozenset[str] = frozenset({"host", "content-length", "transfer-encoding", "cookie"})
_READ_ONLY_POST_SUFFIXES: tuple[str, ...] = (
    "/query",
    "/search",
    "/vector-search",
    "/aggregate",
    "/count",
    "/database-directory/resolve",
    "/invites/preview",
)


def is_read_only_post_path(path: str) -> bool:
    route = path.split("?", 1)[0]
    return route.endswith(_READ_ONLY_POST_SUFFIXES)


def is_mutating_call(method: str, path: str) -> bool:
    if method not in _UNSAFE_METHODS:
        return False
    return not (method == "POST" and is_read_only_post_path(path))


def redirect_error(path: str, response: httpx.Response) -> TerraScaleError | None:
    if response.status_code not in (301, 302, 303, 307, 308):
        return None
    message = "This address redirects to another address. Use the final address as the base URL."
    try:
        target = response.url.join(response.headers["location"])
        if target.host:
            landing = target.raw_path.decode("ascii").split("?", 1)[0]
            route = path.split("?", 1)[0]
            prefix = landing[: -len(route)] if landing.endswith(route) else ""
            message = f"This address redirects to {target.scheme}://{target.netloc.decode('ascii')}{prefix}. Use that as the base URL."
    except (KeyError, ValueError, httpx.InvalidURL):
        pass
    return TerraScaleError("http", "redirected", message, status=response.status_code)


@dataclass(frozen=True, slots=True)
class RequestOptions:
    timeout: float | None = None
    max_attempts: int | None = None
    headers: Mapping[str, str] | None = None
    bypass_cache: bool = False


@dataclass(frozen=True, slots=True)
class TransportConfig:
    base_url: str
    api_key: str | None = None
    token: str | None = None
    timeout: float | None = DEFAULT_TIMEOUT_SECONDS
    max_attempts: int = DEFAULT_MAX_ATTEMPTS
    forward_bookmarks: bool = True
    bookmark_ttl: float = DEFAULT_BOOKMARK_TTL_SECONDS
    etag_cache_size: int = 256
    headers: Mapping[str, str] | None = None
    region_urls: Mapping[str, str] | None = None


@dataclass(slots=True)
class PreparedCall:
    method: str
    path: str
    path_with_query: str
    scope: str
    db_key: str | None
    read_project_key: str | None
    inferred_project: bool
    idempotent: bool
    auth_override: bool
    has_bookmark: bool
    bypass_cache: bool
    headers: dict[str, str]
    body_bytes: bytes | None
    timeout: float | None
    max_attempts: int
    revision: int
    files_root: str | None = None
    download: bool = False


class DirectRequests:
    __slots__ = ("_client", "_defaults", "_timeout_extension", "_connections", "_asynchronous")

    def __init__(self, client: httpx.Client | httpx.AsyncClient) -> None:
        self._client = client
        self._defaults = client.headers.multi_items()
        self._timeout_extension: tuple[float | None, dict[str, Any]] = (None, {"timeout": httpx.Timeout(None).as_dict()})
        self._connections: dict[bytes, AsyncConnections | SyncConnections | None] = {}
        self._asynchronous = isinstance(client, httpx.AsyncClient)

    def request(
        self,
        method: str,
        url: httpx.URL,
        *,
        headers: Mapping[str, str],
        content: bytes | None,
        timeout: float | None,
        follow_redirects: Any,
    ) -> Any:
        if not self._is_special(headers):
            connections = self._connections_for(url)
            if connections is not None:
                return connections.request(method, encode_request(method, url.raw_path, self._items(method, url, headers, content), content), timeout)
        request = self.build(method, url, headers=headers, content=content, timeout=timeout)
        return self._client.send(request, follow_redirects=follow_redirects)

    def build(self, method: str, url: httpx.URL, *, headers: Mapping[str, str], content: bytes | None, timeout: float | None) -> httpx.Request:
        if self._is_special(headers):
            return self._client.build_request(method, url, headers=headers, content=content, timeout=timeout)
        known, extensions = self._timeout_extension
        if timeout != known:
            extensions = {"timeout": httpx.Timeout(timeout).as_dict()}
            self._timeout_extension = (timeout, extensions)
        items = self._items(method, url, headers, content)
        request = httpx.Request(method, url, headers=items, stream=httpx.ByteStream(content or b""), extensions=extensions)
        request.read()
        return request

    def _is_special(self, headers: Mapping[str, str]) -> bool:
        return bool(self._client.cookies) or not _MANAGED_HEADERS.isdisjoint(headers)

    def _items(self, method: str, url: httpx.URL, headers: Mapping[str, str], content: bytes | None) -> list[tuple[str, str]]:
        items = [pair for pair in self._defaults if pair[0] not in headers]
        items.extend(headers.items())
        items.append(("host", url.netloc.decode("ascii")))
        if content or method in _BODY_METHODS:
            items.append(("content-length", str(len(content) if content else 0)))
        return items

    def _connections_for(self, url: httpx.URL) -> AsyncConnections | SyncConnections | None:
        if self._asynchronous and not _in_asyncio():
            return None
        key = url.raw_scheme + url.netloc
        if key not in self._connections:
            self._connections[key] = open_connections(self._client, url)
        return self._connections[key]

    def close(self) -> None:
        for connections in self._connections.values():
            if connections is not None:
                connections.close()


def _in_asyncio() -> bool:
    try:
        asyncio.get_running_loop()
    except RuntimeError:
        return False
    return True


def validate_base_url(base_url: str) -> str:
    if not isinstance(base_url, str) or not base_url.strip():
        raise TerraScaleError("invalid", "invalid_request", "base_url must be a non-empty HTTP(S) URL.")
    parsed = urlparse(base_url.strip())
    if parsed.scheme not in ("http", "https") or not parsed.netloc:
        raise TerraScaleError("invalid", "invalid_request", "base_url must be a valid http:// or https:// URL.")
    return trim_trailing_slashes(base_url.strip())


def validate_header_value(value: str) -> bool:
    return _BAD_HEADER_VALUE_SEARCH(value) is None


def bearer_header(token: str | None, api_key: str | None) -> tuple[str | None, TerraScaleError | None]:
    if token == "":
        return None, TerraScaleError("invalid", "empty_token", "The supplied token is empty; the request was not sent.")
    bearer = token or api_key
    if not bearer:
        return None, None
    if not validate_header_value(bearer):
        return None, TerraScaleError(
            "invalid", "invalid_request", "The token or API key is not a valid HTTP header value; the request was not sent."
        )
    return f"Bearer {bearer}", None


def normalize_headers(headers: Mapping[str, str] | None) -> dict[str, str]:
    out: dict[str, str] = {}
    if not headers:
        return out
    for raw_name, raw_value in headers.items():
        name = raw_name.lower() if type(raw_name) is str else str(raw_name).lower()
        value = raw_value if type(raw_value) is str else str(raw_value)
        if _HEADER_NAME_MATCH(name) is None or _BAD_HEADER_VALUE_SEARCH(value) is not None:
            raise TerraScaleError(
                "invalid",
                "invalid_request",
                f"Header {raw_name!r} has an invalid HTTP name or value; the request was not sent.",
            )
        out[name] = value
    return out


def read_headers(response: httpx.Response) -> dict[str, str]:
    out: dict[str, str] = {}
    for name, value in response.headers.multi_items():
        out[name] = f"{out[name]}, {value}" if name in out else value
    return out


def classify_transport_exception(exc: httpx.HTTPError, timeout: float | None) -> tuple[TerraScaleError, bool]:
    if isinstance(exc, httpx.ConnectTimeout):
        err = TerraScaleError("timeout", "timeout", f"Connection timed out after {timeout or 0}s.")
        return err, True
    if isinstance(exc, httpx.TimeoutException):
        err = TerraScaleError("timeout", "timeout", f"Request timed out after {timeout or 0}s.")
        return err, False
    if isinstance(exc, httpx.ConnectError):
        err = TerraScaleError("network", "network_error", f"Network connection failed: {exc}")
        return err, True
    err = TerraScaleError("network", "network_error", f"Network request failed: {exc}")
    return err, False


def retry_delay_seconds(error: TerraScaleError, attempt: int) -> float | None:
    if error.retry_after_seconds is not None:
        if error.retry_after_seconds > MAX_RETRY_AFTER_SECONDS:
            return None
        return error.retry_after_seconds
    cap: float = min(_MAX_DELAY_SECONDS, _BASE_DELAY_SECONDS * (2 ** min(attempt - 1, 16)))
    return random.random() * cap


def is_pin_fallback_error(error: TerraScaleError) -> bool:
    return error.kind in ("network", "timeout") or (error.kind == "http" and error.status is not None and error.status >= 500)


def parse_json_bytes(raw: bytes, status: int) -> Any:
    if not raw:
        raise TerraScaleError("parse", "empty_response", "Expected a JSON response body but the body was empty.", status=status)
    try:
        return json.loads(raw)
    except (ValueError, UnicodeDecodeError) as exc:
        if not raw.strip():
            raise TerraScaleError("parse", "empty_response", "Expected a JSON response body but the body was empty.", status=status) from exc
        raise TerraScaleError("parse", "invalid_json", f"Failed to parse JSON response: {exc}", status=status) from exc


def handle_fast_post_response(
    state: Any,
    path: str,
    scope: str,
    db_key: str,
    response: httpx.Response,
    *,
    idempotent: bool,
    bookmark_header: str,
    affinity_header: str,
    regions_header: str,
    http_error_fn: Any,
    judge_retry_fn: Any,
) -> tuple[bool, Any]:
    status = response.status_code
    if 200 <= status < 300:
        bm = response.headers.get(bookmark_header)
        if bm:
            state.bookmarks.observe(bm, scope)
        aff = response.headers.get(affinity_header)
        if aff:
            state.affinity.observe("POST", aff)
        reg = response.headers.get(regions_header)
        if reg:
            state.region_hints.observe(db_key, reg)
        return True, parse_json_bytes(response.content, status)
    if status in (301, 302, 303, 307, 308):
        redirected = redirect_error(path, response)
        if redirected is not None:
            raise redirected
    err = http_error_fn(response)
    if status in (401, 403):
        state.etag_cache.clear()
        state.in_flight.clear()
        state.read_tokens.clear()
    retry, outcome_unknown = judge_retry_fn(err, idempotent=idempotent, fallback=False, never_connected=False)
    if retry and state.max_attempts > 1:
        return False, err.with_retry_info(retry, outcome_unknown)
    raise err.with_retry_info(retry, outcome_unknown)


def fast_post_exception(
    state: Any,
    exc: httpx.HTTPError,
    *,
    idempotent: bool,
    judge_retry_fn: Any,
) -> float | None:
    raw_err, never_connected = state.classify_transport_exception(exc, state.timeout)
    retry, unknown = judge_retry_fn(raw_err, idempotent=idempotent, fallback=False, never_connected=never_connected)
    err = raw_err.with_retry_info(retry, unknown)
    if not retry or state.max_attempts <= 1:
        raise err from exc
    delay = retry_delay_seconds(err, 1)
    if delay is None:
        raise err from exc
    return delay


def fast_post_error_delay(err: TerraScaleError) -> float:
    delay = retry_delay_seconds(err, 1)
    if delay is None:
        raise err
    return delay
