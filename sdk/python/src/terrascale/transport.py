from __future__ import annotations

import asyncio
import copy
import json
import time
from collections.abc import AsyncIterator, Iterator, Mapping
from contextlib import asynccontextmanager, contextmanager
from dataclasses import replace
from typing import Any
from urllib.parse import quote

import httpx

from .cache import (
    AFFINITY_HEADER,
    BOOKMARK_HEADER,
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
    REQUEST_ID_HEADER,
    TerraScaleError,
    http_error_from_response,
    judge_retry,
)
from .models import ReadCacheInfo
from .paths import append_query
from .transport_helpers import (
    DEFAULT_MAX_ATTEMPTS,
    DEFAULT_TIMEOUT_SECONDS,
    STREAM_READ_TIMEOUT_SECONDS,
    PreparedCall,
    RequestOptions,
    TransportConfig,
    is_cacheable_response as _is_cacheable_response,
    is_mutating_call as _is_mutating_call,
    is_pin_fallback_error as _is_pin_fallback_error,
    normalize_headers as _normalize_headers,
    parse_json_bytes as _parse_json_bytes,
    redirect_error as _redirect_error,
    retry_delay_seconds as _retry_delay_seconds,
    validate_base_url as _validate_base_url,
    validate_header_value as _validate_header_value,
    handle_fast_post_response as _handle_fast_post_response,
    fast_post_error_delay as _fast_post_error_delay,
    fast_post_exception as _fast_post_exception,
)

_EMPTY_CACHE_INFO = ReadCacheInfo()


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
        self._cached_bearer_source: str | None = None
        self._cached_bearer_header: str | None = None
        self._has_default_auth = "authorization" in self.default_headers
        self._has_default_bookmark = BOOKMARK_HEADER in self.default_headers
        self._has_default_affinity = AFFINITY_HEADER in self.default_headers
        self._base_post_headers = dict(self.default_headers)
        self._base_post_headers.setdefault("accept", "application/json")
        self._base_post_headers["content-type"] = "application/json"
        self._cached_fast_headers: httpx.Headers | None = None
        self._cached_fast_headers_bearer: str | None = None
        self._url_cache: dict[str, httpx.URL] = {}

    def fast_post_headers(self, scope: str) -> httpx.Headers | dict[str, str] | None:
        if self._has_default_auth or self._has_default_bookmark or self._has_default_affinity:
            return None
        bearer = self._bearer_header()
        if bearer is None:
            return None
        bookmark = self.bookmarks.for_scope(scope) if self.forward_bookmarks else None
        affinity = self.affinity.value
        if bookmark is None and affinity is None:
            if self._cached_fast_headers is None or self._cached_fast_headers_bearer != bearer:
                self._cached_fast_headers = httpx.Headers({**self._base_post_headers, "authorization": bearer})
                self._cached_fast_headers_bearer = bearer
            return self._cached_fast_headers
        headers = {**self._base_post_headers, "authorization": bearer}
        if bookmark is not None:
            headers[BOOKMARK_HEADER] = bookmark
        if affinity is not None:
            headers[AFFINITY_HEADER] = affinity
        return headers

    def cached_url(self, url: str) -> httpx.URL:
        cached = self._url_cache.get(url)
        if cached is None:
            cached = httpx.URL(url)
            if len(self._url_cache) < 512:
                self._url_cache[url] = cached
        return cached

    def _bearer_header(self) -> str | None:
        if self.token is not None:
            if self.token == "":
                raise TerraScaleError("invalid", "empty_token", "The supplied token is empty; the request was not sent.")
            bearer = self.token
        elif self.api_key:
            bearer = self.api_key
        else:
            return None
        if bearer == self._cached_bearer_source and self._cached_bearer_header is not None:
            return self._cached_bearer_header
        if not _validate_header_value(bearer):
            raise TerraScaleError("invalid", "invalid_request", "The token or API key is not a valid HTTP header value; the request was not sent.")
        header = f"Bearer {bearer}"
        self._cached_bearer_source = bearer
        self._cached_bearer_header = header
        return header

    def prepare_fast_post(
        self,
        path: str,
        scope: str,
        db_key: str,
        body_bytes: bytes,
        *,
        idempotent: bool,
        options: RequestOptions | None,
    ) -> PreparedCall:
        if options is not None and options.headers:
            return self.prepare("POST", path, body_bytes=body_bytes, idempotent=idempotent, options=options)
        headers = dict(self._base_post_headers)
        bookmark: str | None = None
        if self.forward_bookmarks and not self._has_default_bookmark:
            bookmark = self.bookmarks.for_scope(scope)
            if bookmark is not None:
                headers[BOOKMARK_HEADER] = bookmark
        if not self._has_default_affinity:
            affinity = self.affinity.value
            if affinity is not None:
                headers[AFFINITY_HEADER] = affinity
        eff_timeout = self.timeout if (options is None or options.timeout is None) else options.timeout
        eff_attempts = self.max_attempts if (options is None or options.max_attempts is None) else max(1, int(options.max_attempts))
        return PreparedCall(
            method="POST",
            path=path,
            path_with_query=path,
            scope=scope,
            db_key=db_key,
            read_project_key=None,
            inferred_project=False,
            idempotent=idempotent,
            auth_override=self._has_default_auth,
            has_bookmark=bookmark is not None or self._has_default_bookmark,
            bypass_cache=True,
            headers=headers,
            body_bytes=body_bytes,
            timeout=eff_timeout,
            max_attempts=eff_attempts,
            revision=self.session_revision,
        )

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
        self._cached_bearer_source = None
        self._cached_bearer_header = None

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
        body_bytes: bytes | None = None,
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
        payload_bytes: bytes | None = body_bytes
        if payload_bytes is not None:
            headers["content-type"] = "application/json"
        elif json_body is not None:
            try:
                payload_bytes = json.dumps(json_body, separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode("utf-8")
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
            body_bytes=payload_bytes,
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
        bearer_header: str | None = None
        if not edge_token_failed and call.read_project_key is not None:
            cached_token = self.read_tokens.get(call.read_project_key)
            if cached_token is not None:
                used_edge_token = cached_token.token
                if not _validate_header_value(used_edge_token):
                    raise TerraScaleError("invalid", "invalid_request", "The token or API key is not a valid HTTP header value; the request was not sent.")
                bearer_header = f"Bearer {used_edge_token}"
                if call.inferred_project:
                    url = f"{origin}/projects/{quote(cached_token.project_id, safe='')}{call.path_with_query}"
        if used_edge_token is None:
            bearer_header = self._bearer_header()
        req_headers = call.headers if (call.auth_override and call.method == "POST" and call.bypass_cache) else dict(call.headers)
        if not call.auth_override and bearer_header is not None:
            req_headers["authorization"] = bearer_header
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
        if call.method != "GET":
            return parsed, _EMPTY_CACHE_INFO
        etag = response.headers.get("etag")
        cache_control = response.headers.get("cache-control")
        cdn_cache_control = response.headers.get("cloudflare-cdn-cache-control")
        cache_tag = response.headers.get("cache-tag")
        if call.revision == self.session_revision:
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
        self._client = http_client or httpx.Client(follow_redirects=False, limits=httpx.Limits(max_connections=256, max_keepalive_connections=128))

    def close(self) -> None:
        from .queue_batcher import close_sync_queue_batchers
        close_sync_queue_batchers(self)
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
        body_bytes: bytes | None = None,
        idempotent: bool | None = None,
        options: RequestOptions | None = None,
    ) -> Any:
        data, _ = self.json_with_cache(
            method,
            path,
            query=query,
            json_body=json_body,
            body_bytes=body_bytes,
            idempotent=idempotent,
            options=options,
        )
        return data

    def fast_post(
        self,
        path: str,
        scope: str,
        db_key: str,
        body_bytes: bytes,
        *,
        idempotent: bool = False,
        options: RequestOptions | None = None,
    ) -> Any:
        initial_attempt = 1
        if options is None and self.state.region_hints.get(db_key) is None:
            fast = self.state.fast_post_headers(scope)
            if fast is not None:
                if self.state.etag_cache.enabled:
                    self.state.etag_cache.clear()
                url = self.state.cached_url(f"{self.state.root}{path}")
                delay: float | None = None
                try:
                    response = self._client.post(url, headers=fast, content=body_bytes, timeout=self.state.timeout, follow_redirects=False)
                except httpx.HTTPError as exc:
                    delay = _fast_post_exception(self.state, exc, idempotent=idempotent, judge_retry_fn=judge_retry)
                else:
                    ok, payload = _handle_fast_post_response(
                        self.state, path, scope, db_key, response, idempotent=idempotent,
                        bookmark_header=BOOKMARK_HEADER, affinity_header=AFFINITY_HEADER, regions_header=REGIONS_HEADER,
                        http_error_fn=http_error_from_response, judge_retry_fn=judge_retry,
                    )
                    if ok:
                        return payload
                    delay = _fast_post_error_delay(payload)
                if delay:
                    time.sleep(delay)
                initial_attempt = 2
        call = self.state.prepare_fast_post(path, scope, db_key, body_bytes, idempotent=idempotent, options=options)
        if self.state.etag_cache.enabled:
            self.state.etag_cache.clear()
        return self._send_prepared(call, initial_attempt)[0]

    def json_with_cache(
        self,
        method: str,
        path: str,
        *,
        query: Mapping[str, str | None] | None = None,
        json_body: Any = None,
        body_bytes: bytes | None = None,
        idempotent: bool | None = None,
        options: RequestOptions | None = None,
    ) -> tuple[Any, ReadCacheInfo]:
        call = self.state.prepare(
            method,
            path,
            query=query,
            json_body=json_body,
            body_bytes=body_bytes,
            idempotent=idempotent,
            options=options,
        )
        if _is_mutating_call(call.method, call.path):
            self.state.etag_cache.clear()
        return self._send_prepared(call)

    def _send_prepared(self, call: PreparedCall, initial_attempt: int = 1) -> tuple[Any, ReadCacheInfo]:
        edge_token_failed = False
        pin_fallback = False
        attempt = initial_attempt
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
                    self.state.cached_url(url),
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
        self._client = http_client or httpx.AsyncClient(follow_redirects=False, limits=httpx.Limits(max_connections=256, max_keepalive_connections=128))

    async def aclose(self) -> None:
        from .queue_batcher_async import close_async_queue_batchers
        await close_async_queue_batchers(self)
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
        body_bytes: bytes | None = None,
        idempotent: bool | None = None,
        options: RequestOptions | None = None,
    ) -> Any:
        data, _ = await self.json_with_cache(
            method,
            path,
            query=query,
            json_body=json_body,
            body_bytes=body_bytes,
            idempotent=idempotent,
            options=options,
        )
        return data

    async def fast_post(
        self,
        path: str,
        scope: str,
        db_key: str,
        body_bytes: bytes,
        *,
        idempotent: bool = False,
        options: RequestOptions | None = None,
    ) -> Any:
        initial_attempt = 1
        if options is None and self.state.region_hints.get(db_key) is None:
            fast = self.state.fast_post_headers(scope)
            if fast is not None:
                if self.state.etag_cache.enabled:
                    self.state.etag_cache.clear()
                self.state.in_flight.clear()
                url = self.state.cached_url(f"{self.state.root}{path}")
                delay: float | None = None
                try:
                    response = await self._client.post(url, headers=fast, content=body_bytes, timeout=self.state.timeout, follow_redirects=False)
                except httpx.HTTPError as exc:
                    delay = _fast_post_exception(self.state, exc, idempotent=idempotent, judge_retry_fn=judge_retry)
                else:
                    ok, payload = _handle_fast_post_response(
                        self.state, path, scope, db_key, response, idempotent=idempotent,
                        bookmark_header=BOOKMARK_HEADER, affinity_header=AFFINITY_HEADER, regions_header=REGIONS_HEADER,
                        http_error_fn=http_error_from_response, judge_retry_fn=judge_retry,
                    )
                    if ok:
                        return payload
                    delay = _fast_post_error_delay(payload)
                if delay:
                    await asyncio.sleep(delay)
                initial_attempt = 2
        call = self.state.prepare_fast_post(path, scope, db_key, body_bytes, idempotent=idempotent, options=options)
        if self.state.etag_cache.enabled:
            self.state.etag_cache.clear()
        self.state.in_flight.clear()
        return (await self._send_prepared(call, initial_attempt))[0]

    async def json_with_cache(
        self,
        method: str,
        path: str,
        *,
        query: Mapping[str, str | None] | None = None,
        json_body: Any = None,
        body_bytes: bytes | None = None,
        idempotent: bool | None = None,
        options: RequestOptions | None = None,
    ) -> tuple[Any, ReadCacheInfo]:
        call = self.state.prepare(
            method,
            path,
            query=query,
            json_body=json_body,
            body_bytes=body_bytes,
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

    async def _send_prepared(self, call: PreparedCall, initial_attempt: int = 1) -> tuple[Any, ReadCacheInfo]:
        edge_token_failed = False
        pin_fallback = False
        attempt = initial_attempt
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
                    self.state.cached_url(url),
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
