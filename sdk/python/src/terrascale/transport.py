from __future__ import annotations

import asyncio
import copy
import json
import random
import re
import time
from collections.abc import AsyncIterator, Iterator, Mapping
from contextlib import asynccontextmanager, contextmanager
from dataclasses import dataclass, replace
from typing import Any
from urllib.parse import quote, urlparse

import httpx

from .cache import (
    AFFINITY_HEADER,
    BOOKMARK_HEADER,
    DEFAULT_BOOKMARK_TTL_SECONDS,
    READ_TOKEN_HEADER,
    REGIONS_HEADER,
    AffinityState,
    BookmarkState,
    CachedETagEntry,
    ETagReadCache,
    InFlightReads,
    ReadTokenCache,
    RegionHintCache,
    bookmark_scope,
    database_route_key,
    eligible_read_project_key,
    is_inferred_project_path,
)
from .errors import (
    MAX_RETRY_AFTER_SECONDS,
    REQUEST_ID_HEADER,
    TerraScaleError,
    http_error_from_response,
    judge_retry,
)
from .models import ReadCacheInfo
from .paths import append_query, trim_trailing_slashes

DEFAULT_TIMEOUT_SECONDS = 30.0
DEFAULT_MAX_ATTEMPTS = 3
_BASE_DELAY_SECONDS = 0.1
_MAX_DELAY_SECONDS = 2.0
STREAM_READ_TIMEOUT_SECONDS = 60.0

_HEADER_NAME_RE = re.compile(r"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")
_BAD_HEADER_VALUE_RE = re.compile(r"[^\t\x20-\x7e\x80-\xff]")
_UNSAFE_METHODS: frozenset[str] = frozenset({"POST", "PUT", "PATCH", "DELETE"})
_READ_ONLY_POST_SUFFIXES: tuple[str, ...] = (
    "/query",
    "/search",
    "/vector-search",
    "/aggregate",
    "/count",
    "/database-directory/resolve",
    "/invites/preview",
)


def _is_read_only_post_path(path: str) -> bool:
    route = path.split("?", 1)[0]
    return any(route.endswith(suffix) for suffix in _READ_ONLY_POST_SUFFIXES)


def _is_mutating_call(method: str, path: str) -> bool:
    if method not in _UNSAFE_METHODS:
        return False
    return not (method == "POST" and _is_read_only_post_path(path))


def _redirect_error(path: str, response: httpx.Response) -> TerraScaleError | None:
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


@dataclass(frozen=True)
class RequestOptions:
    timeout: float | None = None
    max_attempts: int | None = None
    headers: Mapping[str, str] | None = None
    bypass_cache: bool = False


@dataclass(frozen=True)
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


@dataclass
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


def _validate_base_url(base_url: str) -> str:
    if not isinstance(base_url, str) or not base_url.strip():
        raise TerraScaleError("invalid", "invalid_request", "base_url must be a non-empty HTTP(S) URL.")
    parsed = urlparse(base_url.strip())
    if parsed.scheme not in ("http", "https") or not parsed.netloc:
        raise TerraScaleError("invalid", "invalid_request", "base_url must be a valid http:// or https:// URL.")
    return trim_trailing_slashes(base_url.strip())


def _validate_header_value(value: str) -> bool:
    return not bool(_BAD_HEADER_VALUE_RE.search(value))


def _normalize_headers(headers: Mapping[str, str] | None) -> dict[str, str]:
    out: dict[str, str] = {}
    if not headers:
        return out
    for raw_name, raw_value in headers.items():
        name = str(raw_name).lower()
        value = str(raw_value)
        if not _HEADER_NAME_RE.match(name) or not _validate_header_value(value):
            raise TerraScaleError(
                "invalid",
                "invalid_request",
                f"Header {raw_name!r} has an invalid HTTP name or value; the request was not sent.",
            )
        out[name] = value
    return out


def _retry_delay_seconds(error: TerraScaleError, attempt: int) -> float | None:
    if error.retry_after_seconds is not None:
        if error.retry_after_seconds > MAX_RETRY_AFTER_SECONDS:
            return None
        return error.retry_after_seconds
    cap: float = min(_MAX_DELAY_SECONDS, _BASE_DELAY_SECONDS * (2 ** min(attempt - 1, 16)))
    return random.random() * cap


def _is_pin_fallback_error(error: TerraScaleError) -> bool:
    return error.kind in ("network", "timeout") or (error.kind == "http" and error.status is not None and error.status >= 500)


def _is_cacheable_response(response: httpx.Response) -> bool:
    if response.status_code != 200:
        return False
    etag = response.headers.get("etag")
    if not etag:
        return False
    cache_control = response.headers.get("cache-control", "").lower()
    return "no-store" not in cache_control


def _parse_json_bytes(raw: bytes, status: int) -> Any:
    if not raw or not raw.strip():
        raise TerraScaleError("parse", "empty_response", "Expected a JSON response body but the body was empty.", status=status)
    try:
        return json.loads(raw.decode("utf-8"))
    except (ValueError, UnicodeDecodeError) as exc:
        raise TerraScaleError("parse", "invalid_json", f"Failed to parse JSON response: {exc}", status=status) from exc


class TransportState:
    def __init__(self, config: TransportConfig) -> None:
        self.root = _validate_base_url(config.base_url)
        self.api_key = config.api_key
        self.token = config.token
        self.timeout = config.timeout
        self.max_attempts = max(1, int(config.max_attempts))
        self.forward_bookmarks = config.forward_bookmarks
        self.default_headers = _normalize_headers(config.headers)
        self.bookmarks = BookmarkState(ttl_seconds=config.bookmark_ttl)
        self.affinity = AffinityState()
        self.read_tokens = ReadTokenCache()
        self.region_hints = RegionHintCache(self.root, config.region_urls)
        self.etag_cache = ETagReadCache(config.etag_cache_size)
        self.in_flight = InFlightReads()
        self.session_revision = 1
        self.auth_epoch = 0
        self.last_read_cache_info: ReadCacheInfo | None = None

    @property
    def bookmark(self) -> str | None:
        return self.bookmarks.bookmark

    def set_bookmark(self, bookmark: str | None) -> None:
        self.bookmarks.set_bookmark(bookmark)
        self.etag_cache.clear()
        self.in_flight.clear()

    def set_token(self, token: str | None) -> None:
        if token != self.token:
            self.session_revision += 1
            self.read_tokens = ReadTokenCache()
            self.etag_cache.clear()
            self.in_flight.clear()
        else:
            self.read_tokens.clear()
        self.auth_epoch += 1
        self.token = token

    def clear_read_cache(self) -> None:
        self.etag_cache.clear()
        self.in_flight.clear()

    def prepare(
        self,
        method: str,
        path: str,
        *,
        query: Mapping[str, str | None] | None = None,
        json_body: Any = None,
        idempotent: bool | None = None,
        options: RequestOptions | None = None,
    ) -> PreparedCall:
        headers = dict(self.default_headers)
        headers.setdefault("accept", "application/json")
        scope = bookmark_scope(path)
        bookmark: str | None = None
        if self.forward_bookmarks and BOOKMARK_HEADER not in headers:
            bookmark = self.bookmarks.for_scope(scope)
            if bookmark is not None:
                headers[BOOKMARK_HEADER] = bookmark
        affinity = self.affinity.value
        if affinity is not None and AFFINITY_HEADER not in headers:
            headers[AFFINITY_HEADER] = affinity
        auth_override = "authorization" in headers
        has_bookmark = BOOKMARK_HEADER in headers and bool(headers[BOOKMARK_HEADER])
        if options is not None and options.headers:
            custom = _normalize_headers(options.headers)
            for key, value in custom.items():
                headers[key] = value
                if key == "authorization":
                    auth_override = True
                if key == BOOKMARK_HEADER:
                    has_bookmark = bool(value)
        body_bytes: bytes | None = None
        if json_body is not None:
            try:
                body_bytes = json.dumps(json_body, separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode("utf-8")
            except (TypeError, ValueError) as exc:
                raise TerraScaleError("invalid", "invalid_request", f"Failed to serialize JSON request body: {exc}") from exc
            headers["content-type"] = "application/json"
        path_with_query = append_query(path, query)
        db_key = database_route_key(path)
        read_project_key = None if (has_bookmark or auth_override) else eligible_read_project_key(method, path)
        inferred_project = is_inferred_project_path(path)
        eff_idempotent = (method in ("GET", "HEAD")) if idempotent is None else idempotent
        eff_timeout = self.timeout if (options is None or options.timeout is None) else options.timeout
        eff_attempts = self.max_attempts if (options is None or options.max_attempts is None) else max(1, int(options.max_attempts))
        bypass_cache = bool(options.bypass_cache) if options is not None else False
        return PreparedCall(
            method=method,
            path=path,
            path_with_query=path_with_query,
            scope=scope,
            db_key=db_key,
            read_project_key=read_project_key,
            inferred_project=inferred_project,
            idempotent=eff_idempotent,
            auth_override=auth_override,
            has_bookmark=has_bookmark,
            bypass_cache=bypass_cache,
            headers=headers,
            body_bytes=body_bytes,
            timeout=eff_timeout,
            max_attempts=eff_attempts,
            revision=self.session_revision,
        )

    def resolve_attempt_target(
        self,
        call: PreparedCall,
        *,
        edge_token_failed: bool,
        pin_fallback: bool,
    ) -> tuple[str, dict[str, str], str | None, CachedETagEntry | None]:
        pinned_origin = None if (pin_fallback or call.db_key is None) else self.region_hints.get(call.db_key)
        origin = pinned_origin or self.root
        url = f"{origin}{call.path_with_query}"
        used_edge_token: str | None = None
        bearer: str | None = None
        if not edge_token_failed and call.read_project_key is not None:
            cached_token = self.read_tokens.get(call.read_project_key)
            if cached_token is not None:
                bearer = used_edge_token = cached_token.token
                if call.inferred_project:
                    url = f"{origin}/projects/{quote(cached_token.project_id, safe='')}{call.path_with_query}"
        if used_edge_token is None:
            if self.token is not None:
                if self.token == "":
                    raise TerraScaleError("invalid", "empty_token", "The supplied token is empty; the request was not sent.")
                bearer = self.token
            elif self.api_key:
                bearer = self.api_key
        if bearer is not None and not _validate_header_value(bearer):
            raise TerraScaleError("invalid", "invalid_request", "The token or API key is not a valid HTTP header value; the request was not sent.")
        req_headers = dict(call.headers)
        if not call.auth_override and bearer is not None:
            req_headers["authorization"] = f"Bearer {bearer}"
        cached_entry: CachedETagEntry | None = None
        if (
            call.method == "GET"
            and not call.bypass_cache
            and not call.has_bookmark
            and not call.auth_override
            and "if-none-match" not in req_headers
            and self.etag_cache.enabled
        ):
            cached_entry = self.etag_cache.get(call.revision, url)
            if cached_entry is not None:
                req_headers["if-none-match"] = cached_entry.etag
        return url, req_headers, used_edge_token, cached_entry

    def observe_response(
        self,
        call: PreparedCall,
        url: str,
        response: httpx.Response,
        auth_epoch: int,
        used_edge_token: str | None,
        cached_entry: CachedETagEntry | None,
    ) -> tuple[Any, ReadCacheInfo]:
        if _is_mutating_call(call.method, call.path):
            redirected = _redirect_error(call.path, response)
            if redirected is not None:
                raise redirected
        if call.revision == self.session_revision:
            if _is_mutating_call(call.method, call.path):
                self.etag_cache.clear()
                self.in_flight.clear()
            self.bookmarks.observe(response.headers.get(BOOKMARK_HEADER), call.scope)
            self.affinity.observe(call.method, response.headers.get(AFFINITY_HEADER))
            if call.db_key is not None and response.status_code < 500:
                self.region_hints.observe(call.db_key, response.headers.get(REGIONS_HEADER))
            if (
                (200 <= response.status_code < 300 or response.status_code == 304)
                and not call.auth_override
                and self.auth_epoch == auth_epoch
            ):
                self.read_tokens.observe(response.headers.get(READ_TOKEN_HEADER), call.inferred_project)
            if response.status_code == 404:
                self.etag_cache.delete(call.revision, url)
            elif response.status_code in (401, 403):
                self.etag_cache.clear()
                self.in_flight.clear()
                if not call.auth_override:
                    if response.status_code == 401 and used_edge_token is not None and call.read_project_key is not None:
                        self.read_tokens.evict(call.read_project_key, used_edge_token)
                    else:
                        self.read_tokens.clear()

        req_id = response.headers.get(REQUEST_ID_HEADER)
        if response.status_code == 304 and cached_entry is not None:
            info = ReadCacheInfo(
                etag=response.headers.get("etag") or cached_entry.etag,
                cache_control=response.headers.get("cache-control") or cached_entry.cache_control,
                cdn_cache_control=response.headers.get("cloudflare-cdn-cache-control") or cached_entry.cdn_cache_control,
                cache_tag=response.headers.get("cache-tag") or cached_entry.cache_tag,
                not_modified=True,
                used_read_token=used_edge_token is not None,
                from_cache=True,
                request_id=req_id,
            )
            self.last_read_cache_info = info
            return _parse_json_bytes(cached_entry.payload_bytes, 200), info

        if not (200 <= response.status_code < 300):
            raise http_error_from_response(response)

        raw_bytes = response.content
        parsed = _parse_json_bytes(raw_bytes, response.status_code)
        etag = response.headers.get("etag")
        cache_control = response.headers.get("cache-control")
        cdn_cache_control = response.headers.get("cloudflare-cdn-cache-control")
        cache_tag = response.headers.get("cache-tag")
        if call.method == "GET" and call.revision == self.session_revision:
            if _is_cacheable_response(response) and etag:
                self.etag_cache.put(
                    call.revision,
                    url,
                    CachedETagEntry(
                        etag=etag,
                        cache_control=cache_control,
                        cdn_cache_control=cdn_cache_control,
                        cache_tag=cache_tag,
                        payload_bytes=raw_bytes,
                    ),
                )
            elif cache_control and "no-store" in cache_control.lower():
                self.etag_cache.delete(call.revision, url)

        info = ReadCacheInfo(
            etag=etag,
            cache_control=cache_control,
            cdn_cache_control=cdn_cache_control,
            cache_tag=cache_tag,
            not_modified=False,
            used_read_token=used_edge_token is not None,
            from_cache=False,
            request_id=req_id,
        )
        if call.method == "GET":
            self.last_read_cache_info = info
        return parsed, info

    def prepare_stream(self, path: str, json_body: Any, options: RequestOptions | None) -> PreparedCall:
        stream_options = replace(options or RequestOptions(), bypass_cache=True)
        call = self.prepare("POST", path, json_body=json_body, idempotent=True, options=stream_options)
        call.headers["accept"] = "text/event-stream"
        call.headers["cache-control"] = "no-cache"
        return call

    def stream_target(self, call: PreparedCall) -> tuple[str, dict[str, str], str | None, httpx.Timeout]:
        pinned = None if call.db_key is None else self.region_hints.get(call.db_key)
        url, headers, _, _ = self.resolve_attempt_target(call, edge_token_failed=False, pin_fallback=False)
        return url, headers, pinned, httpx.Timeout(call.timeout, read=STREAM_READ_TIMEOUT_SECONDS)

    def observe_stream(self, call: PreparedCall, response: httpx.Response) -> None:
        if call.revision == self.session_revision and call.db_key is not None and response.status_code < 500:
            self.region_hints.observe(call.db_key, response.headers.get(REGIONS_HEADER))

    def stream_failed(self, call: PreparedCall, pinned: str | None, error: TerraScaleError) -> TerraScaleError:
        if pinned is not None and call.db_key is not None and _is_pin_fallback_error(error):
            self.region_hints.evict(call.db_key, pinned)
        return error

    def classify_transport_exception(self, exc: httpx.HTTPError, timeout: float | None) -> tuple[TerraScaleError, bool]:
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


class SyncTransport:
    def __init__(self, config: TransportConfig, http_client: httpx.Client | None = None) -> None:
        self.state = TransportState(config)
        self._owns_client = http_client is None
        self._client = http_client or httpx.Client(follow_redirects=False)

    def close(self) -> None:
        if self._owns_client:
            self._client.close()

    @contextmanager
    def stream(self, path: str, *, json_body: Any, options: RequestOptions | None = None) -> Iterator[httpx.Response]:
        call = self.state.prepare_stream(path, json_body, options)
        url, headers, pinned, timeout = self.state.stream_target(call)
        request = self._client.build_request(call.method, url, headers=headers, content=call.body_bytes, timeout=timeout)
        try:
            response = self._client.send(request, stream=True)
        except httpx.HTTPError as exc:
            raise self.state.stream_failed(call, pinned, self.state.classify_transport_exception(exc, call.timeout)[0]) from exc
        try:
            self.state.observe_stream(call, response)
            if not (200 <= response.status_code < 300):
                response.read()
                raise self.state.stream_failed(call, pinned, http_error_from_response(response))
            yield response
        finally:
            response.close()

    def json(
        self,
        method: str,
        path: str,
        *,
        query: Mapping[str, str | None] | None = None,
        json_body: Any = None,
        idempotent: bool | None = None,
        options: RequestOptions | None = None,
    ) -> Any:
        data, _ = self.json_with_cache(
            method,
            path,
            query=query,
            json_body=json_body,
            idempotent=idempotent,
            options=options,
        )
        return data

    def json_with_cache(
        self,
        method: str,
        path: str,
        *,
        query: Mapping[str, str | None] | None = None,
        json_body: Any = None,
        idempotent: bool | None = None,
        options: RequestOptions | None = None,
    ) -> tuple[Any, ReadCacheInfo]:
        call = self.state.prepare(
            method,
            path,
            query=query,
            json_body=json_body,
            idempotent=idempotent,
            options=options,
        )
        if _is_mutating_call(call.method, call.path):
            self.state.etag_cache.clear()
        edge_token_failed = False
        pin_fallback = False
        attempt = 1
        while True:
            auth_epoch = self.state.auth_epoch
            pinned_before = None if (pin_fallback or call.db_key is None) else self.state.region_hints.get(call.db_key)
            url, req_headers, used_edge_token, cached_entry = self.state.resolve_attempt_target(
                call,
                edge_token_failed=edge_token_failed,
                pin_fallback=pin_fallback,
            )
            never_connected = False
            try:
                response = self._client.request(
                    call.method,
                    url,
                    headers=req_headers,
                    content=call.body_bytes,
                    timeout=call.timeout,
                    follow_redirects=False if _is_mutating_call(call.method, call.path) else httpx.USE_CLIENT_DEFAULT,
                )
                return self.state.observe_response(call, url, response, auth_epoch, used_edge_token, cached_entry)
            except httpx.HTTPError as exc:
                error, never_connected = self.state.classify_transport_exception(exc, call.timeout)
            except TerraScaleError as exc:
                error = exc

            if pinned_before is not None and call.db_key is not None and _is_pin_fallback_error(error):
                self.state.region_hints.evict(call.db_key, pinned_before)
                pin_fallback = True
            if error.kind == "http" and error.status == 401 and used_edge_token is not None and call.read_project_key is not None:
                self.state.read_tokens.evict(call.read_project_key, used_edge_token)
                edge_token_failed = True
                continue
            if error.kind not in ("http", "network", "timeout"):
                raise error
            fallback = pinned_before is not None and pin_fallback
            retry, outcome_unknown = judge_retry(
                error,
                idempotent=call.idempotent,
                fallback=fallback,
                never_connected=never_connected,
            )
            annotated = error.with_retry_info(retry, outcome_unknown)
            if not retry or attempt >= call.max_attempts:
                raise annotated
            delay = 0.0 if (fallback and error.retry_after_seconds is None) else _retry_delay_seconds(error, attempt)
            if delay is None:
                raise annotated
            if delay > 0:
                time.sleep(delay)
            attempt += 1


class AsyncTransport:
    def __init__(self, config: TransportConfig, http_client: httpx.AsyncClient | None = None) -> None:
        self.state = TransportState(config)
        self._owns_client = http_client is None
        self._client = http_client or httpx.AsyncClient(follow_redirects=False)

    async def aclose(self) -> None:
        if self._owns_client:
            await self._client.aclose()

    @asynccontextmanager
    async def stream(self, path: str, *, json_body: Any, options: RequestOptions | None = None) -> AsyncIterator[httpx.Response]:
        call = self.state.prepare_stream(path, json_body, options)
        url, headers, pinned, timeout = self.state.stream_target(call)
        request = self._client.build_request(call.method, url, headers=headers, content=call.body_bytes, timeout=timeout)
        try:
            response = await self._client.send(request, stream=True)
        except httpx.HTTPError as exc:
            raise self.state.stream_failed(call, pinned, self.state.classify_transport_exception(exc, call.timeout)[0]) from exc
        try:
            self.state.observe_stream(call, response)
            if not (200 <= response.status_code < 300):
                await response.aread()
                raise self.state.stream_failed(call, pinned, http_error_from_response(response))
            yield response
        finally:
            await response.aclose()

    async def json(
        self,
        method: str,
        path: str,
        *,
        query: Mapping[str, str | None] | None = None,
        json_body: Any = None,
        idempotent: bool | None = None,
        options: RequestOptions | None = None,
    ) -> Any:
        data, _ = await self.json_with_cache(
            method,
            path,
            query=query,
            json_body=json_body,
            idempotent=idempotent,
            options=options,
        )
        return data

    async def json_with_cache(
        self,
        method: str,
        path: str,
        *,
        query: Mapping[str, str | None] | None = None,
        json_body: Any = None,
        idempotent: bool | None = None,
        options: RequestOptions | None = None,
    ) -> tuple[Any, ReadCacheInfo]:
        call = self.state.prepare(
            method,
            path,
            query=query,
            json_body=json_body,
            idempotent=idempotent,
            options=options,
        )
        if (
            call.method == "GET"
            and call.read_project_key is not None
            and not call.bypass_cache
            and options is None
            and not call.auth_override
        ):
            join_url = f"{self.state.root}{call.path_with_query}"
            joined: tuple[Any, ReadCacheInfo] = await self.state.in_flight.join(
                call.revision,
                join_url,
                lambda: self._send_prepared(call),
                lambda pair: (copy.deepcopy(pair[0]), pair[1]),
            )
            return joined
        if _is_mutating_call(call.method, call.path):
            self.state.etag_cache.clear()
            self.state.in_flight.clear()
        return await self._send_prepared(call)

    async def _send_prepared(self, call: PreparedCall) -> tuple[Any, ReadCacheInfo]:
        edge_token_failed = False
        pin_fallback = False
        attempt = 1
        while True:
            auth_epoch = self.state.auth_epoch
            pinned_before = None if (pin_fallback or call.db_key is None) else self.state.region_hints.get(call.db_key)
            url, req_headers, used_edge_token, cached_entry = self.state.resolve_attempt_target(
                call,
                edge_token_failed=edge_token_failed,
                pin_fallback=pin_fallback,
            )
            never_connected = False
            try:
                response = await self._client.request(
                    call.method,
                    url,
                    headers=req_headers,
                    content=call.body_bytes,
                    timeout=call.timeout,
                    follow_redirects=False if _is_mutating_call(call.method, call.path) else httpx.USE_CLIENT_DEFAULT,
                )
                return self.state.observe_response(call, url, response, auth_epoch, used_edge_token, cached_entry)
            except httpx.HTTPError as exc:
                error, never_connected = self.state.classify_transport_exception(exc, call.timeout)
            except TerraScaleError as exc:
                error = exc

            if pinned_before is not None and call.db_key is not None and _is_pin_fallback_error(error):
                self.state.region_hints.evict(call.db_key, pinned_before)
                pin_fallback = True
            if error.kind == "http" and error.status == 401 and used_edge_token is not None and call.read_project_key is not None:
                self.state.read_tokens.evict(call.read_project_key, used_edge_token)
                edge_token_failed = True
                continue
            if error.kind not in ("http", "network", "timeout"):
                raise error
            fallback = pinned_before is not None and pin_fallback
            retry, outcome_unknown = judge_retry(
                error,
                idempotent=call.idempotent,
                fallback=fallback,
                never_connected=never_connected,
            )
            annotated = error.with_retry_info(retry, outcome_unknown)
            if not retry or attempt >= call.max_attempts:
                raise annotated
            delay = 0.0 if (fallback and error.retry_after_seconds is None) else _retry_delay_seconds(error, attempt)
            if delay is None:
                raise annotated
            if delay > 0:
                await asyncio.sleep(delay)
            attempt += 1
