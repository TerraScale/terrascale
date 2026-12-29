from __future__ import annotations

import asyncio
import base64
import json
import re
import threading
import time
from collections import OrderedDict
from collections.abc import Awaitable, Callable, Mapping
from dataclasses import dataclass
from functools import wraps
from typing import Any, Concatenate, ParamSpec, TypeVar
from urllib.parse import unquote, urlparse

from .paths import trim_trailing_slashes

BOOKMARK_HEADER = "x-terrascale-bookmark"
AFFINITY_HEADER = "x-terrascale-affinity"
READ_TOKEN_HEADER = "x-terrascale-read-token"
REGIONS_HEADER = "x-terrascale-regions"

DEFAULT_BOOKMARK_TTL_SECONDS = 10.0
EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS = 30.0
REGION_HINT_TTL_SECONDS = 300.0
REGION_HINT_MAX_ENTRIES = 1024

_BOOKMARK_RE = re.compile(r"^(.+):([0-9]+):([0-9]+)$", re.DOTALL)
_DATABASE_SCOPE_RE = re.compile(r"^(?:/projects/([^/?]+))?/databases/([^/?]+)")
_ELIGIBLE_READ_PATH_RE = re.compile(
    r"^(?:/projects/([^/?]+))?/databases/[^/?]+/collections/[^/?]+/(?:documents(?:/[^/?]+)?|count|search)$"
)
_REGION_LABEL_RE = re.compile(r"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$")
_IPV4_RE = re.compile(r"^\d{1,3}(?:\.\d{1,3}){3}$")
_UNSAFE_METHODS: frozenset[str] = frozenset({"POST", "PUT", "PATCH", "DELETE"})

_P = ParamSpec("_P")
_R = TypeVar("_R")


def _locked(method: Callable[Concatenate[Any, _P], _R]) -> Callable[Concatenate[Any, _P], _R]:
    @wraps(method)
    def run(self: Any, /, *args: _P.args, **kwargs: _P.kwargs) -> _R:
        with self._lock:
            return method(self, *args, **kwargs)

    return run


@dataclass(frozen=True)
class ParsedBookmark:
    origin_node: str
    seq: int
    hlc: int


@dataclass(frozen=True)
class BookmarkMark:
    raw: str
    parsed: ParsedBookmark
    expires_at: float | None = None


def parse_bookmark(raw: str | None) -> ParsedBookmark | None:
    if not raw:
        return None
    match = _BOOKMARK_RE.match(raw.strip())
    if not match:
        return None
    return ParsedBookmark(match.group(1), int(match.group(2)), int(match.group(3)))


def is_newer_bookmark(candidate: ParsedBookmark, current: ParsedBookmark | None) -> bool:
    if current is None:
        return True
    return candidate.hlc > current.hlc or (candidate.hlc == current.hlc and candidate.seq > current.seq)


def to_bookmark_mark(raw: str | None, expires_at: float | None = None) -> BookmarkMark | None:
    parsed = parse_bookmark(raw)
    if parsed is None or raw is None:
        return None
    return BookmarkMark(raw.strip(), parsed, expires_at)


def newer_mark(left: BookmarkMark | None, right: BookmarkMark | None) -> BookmarkMark | None:
    if left is None:
        return right
    if right is None or not is_newer_bookmark(right.parsed, left.parsed):
        return left
    return right


def bookmark_scope(path: str) -> str:
    match = _DATABASE_SCOPE_RE.match(path)
    if not match:
        return ""
    return f"{match.group(1) or ''}/{match.group(2) or ''}"


class BookmarkState:
    def __init__(self, initial: str | None = None, ttl_seconds: float = DEFAULT_BOOKMARK_TTL_SECONDS) -> None:
        self._lock = threading.Lock()
        self._marks: dict[str, BookmarkMark] = {}
        self._ttl_seconds = ttl_seconds
        self._pinned: BookmarkMark | None = to_bookmark_mark(initial)
        self._latest: BookmarkMark | None = self._pinned

    @property
    def bookmark(self) -> str | None:
        return self._latest.raw if self._latest is not None else None

    @_locked
    def set_bookmark(self, raw: str | None) -> None:
        mark = to_bookmark_mark(raw)
        self._pinned = mark
        self._latest = mark
        if mark is None:
            self._marks.clear()

    def for_scope(self, scope: str, now: float | None = None) -> str | None:
        if not self._marks and self._pinned is None:
            return None
        with self._lock:
            current_time = time.monotonic() if now is None else now
            scoped = self._marks.get(scope)
            if scoped is not None and scoped.expires_at is not None and current_time >= scoped.expires_at:
                self._marks.pop(scope, None)
                scoped = None
            mark = newer_mark(scoped, self._pinned)
            return mark.raw if mark is not None else None

    def observe(self, raw: str | None, scope: str, now: float | None = None) -> None:
        if not raw:
            return
        with self._lock:
            current_time = time.monotonic() if now is None else now
            expires_at = (current_time + self._ttl_seconds) if self._ttl_seconds > 0 else None
            current = self._marks.get(scope)
            if current is not None and current.expires_at is not None and current_time >= current.expires_at:
                self._marks.pop(scope, None)
                current = None
            if current is not None and raw == current.raw:
                if expires_at is not None:
                    self._marks[scope] = BookmarkMark(current.raw, current.parsed, expires_at)
                return
            mark = to_bookmark_mark(raw, expires_at)
            if mark is not None and newer_mark(current, mark) is mark:
                self._marks[scope] = mark
                self._latest = newer_mark(self._latest, mark)


@dataclass(frozen=True)
class AffinityMark:
    raw: str
    expires_at: int


class AffinityState:
    def __init__(self) -> None:
        self._mark: AffinityMark | None = None

    @property
    def value(self) -> str | None:
        mark = self._mark
        if mark is None:
            return None
        if mark.expires_at > time.time():
            return mark.raw
        self._mark = None
        return None

    def observe(self, method: str, header_value: str | None) -> None:
        if method not in _UNSAFE_METHODS or not header_value:
            return
        dot = header_value.rfind(".")
        if dot <= 0 or dot == len(header_value) - 1:
            return
        tail = header_value[dot + 1 :]
        if not (tail.isascii() and tail.isdigit()):
            return
        self._mark = AffinityMark(header_value, int(tail))


@dataclass(frozen=True)
class CachedReadToken:
    project_id: str
    token: str
    expires_at: int


def parse_edge_read_token(raw: str | None) -> CachedReadToken | None:
    if not raw or "\r" in raw or "\n" in raw:
        return None
    parts = raw.split(".")
    if len(parts) != 3 or parts[0] != "v0" or not parts[1] or not parts[2]:
        return None
    segment = parts[1]
    padded = segment + "=" * ((4 - (len(segment) % 4)) % 4)
    try:
        decoded = base64.urlsafe_b64decode(padded.encode("ascii")).decode("utf-8")
        parsed = json.loads(decoded)
    except (ValueError, UnicodeDecodeError):
        return None
    if not isinstance(parsed, dict):
        return None
    project_id = parsed.get("p")
    scope = parsed.get("s")
    exp = parsed.get("exp")
    if (
        not isinstance(project_id, str)
        or not project_id
        or scope != "read"
        or not isinstance(exp, int)
        or isinstance(exp, bool)
        or exp <= 0
    ):
        return None
    return CachedReadToken(project_id=project_id, token=raw, expires_at=exp)


class ReadTokenCache:
    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._entries: dict[str, CachedReadToken] = {}

    @_locked
    def get(self, project_key: str, now_seconds: float | None = None) -> CachedReadToken | None:
        now = time.time() if now_seconds is None else now_seconds
        entry = self._entries.get(project_key)
        if entry is None:
            return None
        if entry.expires_at > now + EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS:
            return entry
        self._entries.pop(project_key, None)
        return None

    @_locked
    def observe(self, raw: str | None, inferred_project: bool, now_seconds: float | None = None) -> None:
        now = time.time() if now_seconds is None else now_seconds
        entry = parse_edge_read_token(raw)
        if entry is None or entry.expires_at <= now + EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS:
            return
        self._put(entry.project_id, entry)
        if inferred_project:
            self._put("", entry)

    @_locked
    def evict(self, project_key: str, token: str) -> None:
        current = self._entries.get(project_key)
        if current is not None and current.token == token:
            self._entries.pop(project_key, None)
        if project_key == "":
            for key in [k for k, v in self._entries.items() if v.token == token]:
                self._entries.pop(key, None)
            return
        inferred = self._entries.get("")
        if inferred is not None and inferred.token == token:
            self._entries.pop("", None)

    def clear(self) -> None:
        if not self._entries:
            return
        with self._lock:
            self._entries.clear()

    def _put(self, key: str, entry: CachedReadToken) -> None:
        existing = self._entries.get(key)
        if existing is None or entry.expires_at >= existing.expires_at:
            self._entries[key] = entry


def eligible_read_project_key(method: str, path: str) -> str | None:
    if method != "GET":
        return None
    route = path.split("?", 1)[0]
    match = _ELIGIBLE_READ_PATH_RE.match(route)
    if not match:
        return None
    segment = match.group(1)
    if segment is None:
        return ""
    return unquote(segment)


def is_inferred_project_path(path: str) -> bool:
    return path.startswith("/databases/")


def database_route_key(path: str) -> str | None:
    route = path.split("?", 1)[0].lstrip("/")
    if not route:
        return None
    parts = route.split("/")
    if parts[0] == "databases" and len(parts) > 1 and parts[1]:
        return f"/{unquote(parts[1])}"
    if parts[0] == "projects" and len(parts) > 3 and parts[2] == "databases" and parts[1] and parts[3]:
        return f"{unquote(parts[1])}/{unquote(parts[3])}"
    return None


class RegionHintCache:
    def __init__(self, base_url: str, region_urls: Mapping[str, str] | None = None) -> None:
        self._lock = threading.Lock()
        self._base_url = trim_trailing_slashes(base_url)
        self._region_urls: dict[str, str] = {}
        if region_urls:
            for key, value in region_urls.items():
                region = key.strip().lower()
                url = value.strip()
                parsed = urlparse(url)
                if region and _REGION_LABEL_RE.match(region) and parsed.scheme in ("http", "https") and parsed.netloc:
                    self._region_urls[region] = trim_trailing_slashes(url)
        self._entries: OrderedDict[str, tuple[str, float]] = OrderedDict()
        self._origin_template: tuple[str, str, str] | None = self._build_origin_template()

    def _build_origin_template(self) -> tuple[str, str, str] | None:
        parsed = urlparse(self._base_url)
        if parsed.scheme not in ("http", "https") or not parsed.hostname:
            return None
        host = parsed.hostname.lower()
        if host in ("", "localhost") or host.endswith(".localhost") or ":" in host or _IPV4_RE.match(host) or "." not in host:
            return None
        if host.startswith("www.") and "." in host[4:]:
            host = host[4:]
        port = f":{parsed.port}" if parsed.port else ""
        return parsed.scheme, host, port

    def get(self, db_key: str, now: float | None = None) -> str | None:
        if not self._entries:
            return None
        with self._lock:
            current_time = time.time() if now is None else now
            entry = self._entries.get(db_key)
            if entry is None:
                return None
            origin, expires_at = entry
            if expires_at > current_time:
                return origin
            self._entries.pop(db_key, None)
            return None

    def observe(self, db_key: str, header_value: str | None, now: float | None = None) -> None:
        if not header_value:
            return
        with self._lock:
            region: str | None = None
            for part in header_value.split(","):
                candidate = part.strip().lower()
                if candidate and _REGION_LABEL_RE.match(candidate):
                    region = candidate
                    break
            if region is None:
                return
            origin = self._resolve_origin(region)
            if origin is None or origin == self._base_url:
                return
            current_time = time.time() if now is None else now
            if db_key not in self._entries and len(self._entries) >= REGION_HINT_MAX_ENTRIES:
                expired = [k for k, (_, exp) in self._entries.items() if exp <= current_time]
                for k in expired:
                    self._entries.pop(k, None)
                if len(self._entries) >= REGION_HINT_MAX_ENTRIES:
                    self._entries.popitem(last=False)
            self._entries.pop(db_key, None)
            self._entries[db_key] = (origin, current_time + REGION_HINT_TTL_SECONDS)

    @_locked
    def evict(self, db_key: str, origin: str) -> None:
        current = self._entries.get(db_key)
        if current is not None and current[0] == origin:
            self._entries.pop(db_key, None)

    def clear(self) -> None:
        if not self._entries:
            return
        with self._lock:
            self._entries.clear()

    def _resolve_origin(self, region: str) -> str | None:
        override = self._region_urls.get(region)
        if override is not None:
            return override
        template = self._origin_template
        if template is None:
            return None
        scheme, host, port = template
        if host.startswith(f"{region}."):
            return None
        return f"{scheme}://{region}.{host}{port}"


@dataclass(frozen=True)
class CachedETagEntry:
    etag: str
    cache_control: str | None
    cdn_cache_control: str | None
    cache_tag: str | None
    payload_bytes: bytes


class ETagReadCache:
    def __init__(self, max_entries: int = 256) -> None:
        self._lock = threading.Lock()
        self._max_entries = max(0, max_entries)
        self._entries: OrderedDict[tuple[int, str], CachedETagEntry] = OrderedDict()

    @property
    def enabled(self) -> bool:
        return self._max_entries > 0

    @_locked
    def get(self, revision: int, url: str) -> CachedETagEntry | None:
        if self._max_entries <= 0:
            return None
        key = (revision, url)
        entry = self._entries.get(key)
        if entry is not None:
            self._entries.move_to_end(key)
        return entry

    @_locked
    def put(self, revision: int, url: str, entry: CachedETagEntry) -> None:
        if self._max_entries <= 0:
            return
        key = (revision, url)
        self._entries[key] = entry
        self._entries.move_to_end(key)
        while len(self._entries) > self._max_entries:
            self._entries.popitem(last=False)

    @_locked
    def delete(self, revision: int, url: str) -> None:
        self._entries.pop((revision, url), None)

    def clear(self) -> None:
        if not self._entries:
            return
        with self._lock:
            self._entries.clear()


def _consume_task_exception(task: asyncio.Task[Any]) -> None:
    if not task.cancelled():
        task.exception()


@dataclass
class _PendingRead:
    task: asyncio.Task[Any]
    waiters: int = 0


class InFlightReads:
    def __init__(self) -> None:
        self._pending: dict[tuple[int, str], _PendingRead] = {}

    def clear(self) -> None:
        self._pending.clear()

    async def join(
        self,
        revision: int,
        url: str,
        send: Callable[[], Awaitable[Any]],
        clone: Callable[[Any], Any],
    ) -> Any:
        key = (revision, url)
        entry = self._pending.get(key)
        if entry is None:
            task: asyncio.Task[Any] = asyncio.create_task(self._run(key, send))
            task.add_done_callback(_consume_task_exception)
            entry = _PendingRead(task=task)
            self._pending[key] = entry
        entry.waiters += 1
        try:
            result = await asyncio.shield(entry.task)
            return clone(result)
        finally:
            entry.waiters -= 1
            if entry.waiters <= 0 and not entry.task.done():
                if self._pending.get(key) is entry:
                    self._pending.pop(key, None)
                entry.task.cancel()

    async def _run(
        self,
        key: tuple[int, str],
        send: Callable[[], Awaitable[Any]],
    ) -> Any:
        try:
            return await send()
        finally:
            current = self._pending.get(key)
            if current is not None and current.task is asyncio.current_task():
                self._pending.pop(key, None)
