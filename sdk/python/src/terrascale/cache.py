from __future__ import annotations

import asyncio
import base64
import json
import re
import threading
import time
from collections import OrderedDict
from collections.abc import Mapping
from dataclasses import dataclass
from typing import Any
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

_REGION_LABEL_MATCH = re.compile(r"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$").match
_IPV4_MATCH = re.compile(r"^\d{1,3}(?:\.\d{1,3}){3}$").match
_UNSAFE_METHODS: frozenset[str] = frozenset({"POST", "PUT", "PATCH", "DELETE"})
_ELIGIBLE_LEAF_NAMES: frozenset[str] = frozenset({"documents", "count", "search"})


def _trim(raw: str) -> str:
    if not raw:
        return ""
    if " " < raw[0] < "\x7f" and " " < raw[-1] < "\x7f":
        return raw
    return raw.strip()


@dataclass(frozen=True, slots=True)
class ParsedBookmark:
    origin_node: str
    seq: int
    hlc: int


@dataclass(frozen=True, slots=True)
class BookmarkMark:
    raw: str
    parsed: ParsedBookmark
    expires_at: float | None = None


def parse_bookmark(raw: str | None) -> ParsedBookmark | None:
    if not raw:
        return None
    s = raw if (" " < raw[0] < "\x7f" and " " < raw[-1] < "\x7f") else raw.strip()
    if not s:
        return None
    parts = s.rsplit(":", 2)
    if len(parts) != 3:
        return None
    origin, seq_s, hlc_s = parts
    if not origin or not seq_s or not hlc_s:
        return None
    if not (seq_s.isascii() and seq_s.isdigit() and hlc_s.isascii() and hlc_s.isdigit()):
        return None
    return ParsedBookmark(origin, int(seq_s), int(hlc_s))


def is_newer_bookmark(candidate: ParsedBookmark, current: ParsedBookmark | None) -> bool:
    if current is None:
        return True
    return candidate.hlc > current.hlc or (candidate.hlc == current.hlc and candidate.seq > current.seq)


def to_bookmark_mark(raw: str | None, expires_at: float | None = None) -> BookmarkMark | None:
    if not raw:
        return None
    s = raw if (" " < raw[0] < "\x7f" and " " < raw[-1] < "\x7f") else raw.strip()
    if not s:
        return None
    parts = s.rsplit(":", 2)
    if len(parts) != 3:
        return None
    origin, seq_s, hlc_s = parts
    if not origin or not seq_s or not hlc_s:
        return None
    if not (seq_s.isascii() and seq_s.isdigit() and hlc_s.isascii() and hlc_s.isdigit()):
        return None
    return BookmarkMark(s, ParsedBookmark(origin, int(seq_s), int(hlc_s)), expires_at)


def newer_mark(left: BookmarkMark | None, right: BookmarkMark | None) -> BookmarkMark | None:
    if left is None:
        return right
    if right is None:
        return left
    rc = right.parsed
    lc = left.parsed
    if rc.hlc > lc.hlc or (rc.hlc == lc.hlc and rc.seq > lc.seq):
        return right
    return left


def bookmark_scope(path: str) -> str:
    if path.startswith("/databases/"):
        slash = path.find("/", 11)
        db = path[11:] if slash == -1 else path[11:slash]
        q = db.find("?")
        if q != -1:
            db = db[:q]
        return f"/{db}" if db else ""
    if path.startswith("/projects/"):
        p_end = path.find("/", 10)
        if p_end <= 10 or path[p_end : p_end + 11] != "/databases/":
            return ""
        proj = path[10:p_end]
        if "?" in proj:
            return ""
        d_start = p_end + 11
        slash = path.find("/", d_start)
        db = path[d_start:] if slash == -1 else path[d_start:slash]
        q = db.find("?")
        if q != -1:
            db = db[:q]
        if not db:
            return ""
        return f"{proj}/{db}"
    return ""


class BookmarkState:
    __slots__ = ("_lock", "_marks", "_ttl_seconds", "_pinned", "_latest", "_last_scope", "_last_mark")

    def __init__(self, initial: str | None = None, ttl_seconds: float = DEFAULT_BOOKMARK_TTL_SECONDS) -> None:
        self._lock = threading.Lock()
        self._marks: dict[str, BookmarkMark] = {}
        self._ttl_seconds = ttl_seconds
        self._pinned: BookmarkMark | None = to_bookmark_mark(initial)
        self._latest: BookmarkMark | None = self._pinned
        self._last_scope: str | None = None
        self._last_mark: BookmarkMark | None = None

    @property
    def bookmark(self) -> str | None:
        latest = self._latest
        return latest.raw if latest is not None else None

    def set_bookmark(self, raw: str | None) -> None:
        mark = to_bookmark_mark(raw)
        with self._lock:
            self._pinned = mark
            self._latest = mark
            if mark is None:
                self._marks.clear()
                self._last_scope = None
                self._last_mark = None

    def for_scope(self, scope: str, now: float | None = None) -> str | None:
        if self._pinned is None and not self._marks:
            return None
        with self._lock:
            if scope == self._last_scope:
                scoped = self._last_mark
            else:
                scoped = self._marks.get(scope)
            if scoped is not None:
                exp = scoped.expires_at
                if exp is not None:
                    current_time = time.monotonic() if now is None else now
                    if current_time >= exp:
                        self._marks.pop(scope, None)
                        if scope == self._last_scope:
                            self._last_scope = None
                            self._last_mark = None
                        scoped = None
            mark = newer_mark(scoped, self._pinned)
            return mark.raw if mark is not None else None

    def observe(self, raw: str | None, scope: str, now: float | None = None) -> None:
        if not raw:
            return
        with self._lock:
            current_time = time.monotonic() if now is None else now
            expires_at = (current_time + self._ttl_seconds) if self._ttl_seconds > 0 else None
            if scope == self._last_scope:
                current = self._last_mark
            else:
                current = self._marks.get(scope)
            if current is not None and current.expires_at is not None and current_time >= current.expires_at:
                self._marks.pop(scope, None)
                if scope == self._last_scope:
                    self._last_scope = None
                    self._last_mark = None
                current = None
            if current is not None and raw == current.raw:
                if expires_at is not None:
                    refreshed = BookmarkMark(current.raw, current.parsed, expires_at)
                    self._marks[scope] = refreshed
                    self._last_scope = scope
                    self._last_mark = refreshed
                return
            mark = to_bookmark_mark(raw, expires_at)
            if mark is not None and newer_mark(current, mark) is mark:
                self._marks[scope] = mark
                self._last_scope = scope
                self._last_mark = mark
                self._latest = newer_mark(self._latest, mark)


@dataclass(frozen=True, slots=True)
class AffinityMark:
    raw: str
    expires_at: int


class AffinityState:
    __slots__ = ("_mark",)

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
        if not header_value or method not in _UNSAFE_METHODS:
            return
        dot = header_value.rfind(".")
        if dot <= 0 or dot == len(header_value) - 1:
            return
        tail = header_value[dot + 1 :]
        if not (tail.isascii() and tail.isdigit()):
            return
        self._mark = AffinityMark(header_value, int(tail))


@dataclass(frozen=True, slots=True)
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
    __slots__ = ("_lock", "_entries")

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._entries: dict[str, CachedReadToken] = {}

    def get(self, project_key: str, now_seconds: float | None = None) -> CachedReadToken | None:
        if not self._entries:
            return None
        with self._lock:
            entry = self._entries.get(project_key)
            if entry is None:
                return None
            now = time.time() if now_seconds is None else now_seconds
            if entry.expires_at > now + EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS:
                return entry
            self._entries.pop(project_key, None)
            return None

    def observe(self, raw: str | None, inferred_project: bool, now_seconds: float | None = None) -> None:
        if not raw:
            return
        entry = parse_edge_read_token(raw)
        if entry is None:
            return
        now = time.time() if now_seconds is None else now_seconds
        if entry.expires_at <= now + EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS:
            return
        with self._lock:
            self._put(entry.project_id, entry)
            if inferred_project:
                self._put("", entry)

    def evict(self, project_key: str, token: str) -> None:
        if not self._entries:
            return
        with self._lock:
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
    q = path.find("?")
    route = path if q == -1 else path[:q]
    if route.startswith("/projects/"):
        p_end = route.find("/", 10)
        if p_end <= 10 or route[p_end : p_end + 11] != "/databases/":
            return None
        proj_seg = route[10:p_end]
        db_start = p_end + 11
    elif route.startswith("/databases/"):
        proj_seg = None
        db_start = 11
    else:
        return None
    db_end = route.find("/", db_start)
    if db_end <= db_start or route.startswith("tsdb_", db_start) or route[db_end : db_end + 13] != "/collections/":
        return None
    col_start = db_end + 13
    col_end = route.find("/", col_start)
    if col_end <= col_start:
        return None
    tail = route[col_end + 1 :]
    if tail not in _ELIGIBLE_LEAF_NAMES:
        if not tail.startswith("documents/"):
            return None
        doc_seg = tail[10:]
        if not doc_seg or "/" in doc_seg:
            return None
    if proj_seg is None:
        return ""
    return unquote(proj_seg) if "%" in proj_seg else proj_seg


def is_inferred_project_path(path: str) -> bool:
    return path.startswith("/databases/")


def database_route_key(path: str) -> str | None:
    q = path.find("?")
    route = path if q == -1 else path[:q]
    if route.startswith("/databases/"):
        end = route.find("/", 11)
        db = route[11:] if end == -1 else route[11:end]
        if not db:
            return None
        return f"/{unquote(db) if '%' in db else db}"
    if route.startswith("/projects/"):
        p_end = route.find("/", 10)
        if p_end <= 10 or route[p_end : p_end + 11] != "/databases/":
            return None
        d_start = p_end + 11
        d_end = route.find("/", d_start)
        db = route[d_start:] if d_end == -1 else route[d_start:d_end]
        if not db:
            return None
        proj = route[10:p_end]
        return f"{unquote(proj) if '%' in proj else proj}/{unquote(db) if '%' in db else db}"
    stripped = route.lstrip("/")
    if not stripped:
        return None
    parts = stripped.split("/")
    if parts[0] == "databases" and len(parts) > 1 and parts[1]:
        return f"/{unquote(parts[1])}"
    if parts[0] == "projects" and len(parts) > 3 and parts[2] == "databases" and parts[1] and parts[3]:
        return f"{unquote(parts[1])}/{unquote(parts[3])}"
    return None


class RegionHintCache:
    __slots__ = ("_lock", "_base_url", "_base_scheme", "_base_host", "_base_port", "_region_urls", "_entries")

    def __init__(self, base_url: str, region_urls: Mapping[str, str] | None = None) -> None:
        self._lock = threading.Lock()
        self._base_url = trim_trailing_slashes(base_url)
        parsed_base = urlparse(self._base_url)
        base_host = parsed_base.hostname.lower() if parsed_base.hostname else ""
        if (
            parsed_base.scheme in ("http", "https")
            and base_host
            and base_host != "localhost"
            and not base_host.endswith(".localhost")
            and ":" not in base_host
            and not _IPV4_MATCH(base_host)
            and "." in base_host
        ):
            if base_host.startswith("www.") and "." in base_host[4:]:
                base_host = base_host[4:]
            self._base_scheme: str | None = parsed_base.scheme
            self._base_host: str | None = base_host
            self._base_port: str = f":{parsed_base.port}" if parsed_base.port else ""
        else:
            self._base_scheme = None
            self._base_host = None
            self._base_port = ""
        self._region_urls: dict[str, str] = {}
        if region_urls:
            for key, value in region_urls.items():
                region = key.strip().lower()
                url = value.strip()
                parsed = urlparse(url)
                if region and _REGION_LABEL_MATCH(region) and parsed.scheme in ("http", "https") and parsed.netloc:
                    self._region_urls[region] = trim_trailing_slashes(url)
        self._entries: OrderedDict[str, tuple[str, float]] = OrderedDict()

    def get(self, db_key: str, now: float | None = None) -> str | None:
        if not self._entries:
            return None
        with self._lock:
            entry = self._entries.get(db_key)
            if entry is None:
                return None
            current_time = time.time() if now is None else now
            origin, expires_at = entry
            if expires_at > current_time:
                return origin
            self._entries.pop(db_key, None)
            return None

    def observe(self, db_key: str, header_value: str | None, now: float | None = None) -> None:
        if not header_value:
            return
        region: str | None = None
        for part in header_value.split(","):
            candidate = _trim(part).lower()
            if candidate and _REGION_LABEL_MATCH(candidate):
                region = candidate
                break
        if region is None:
            return
        origin = self._resolve_origin(region)
        if origin is None or origin == self._base_url:
            return
        current_time = time.time() if now is None else now
        with self._lock:
            if db_key not in self._entries and len(self._entries) >= REGION_HINT_MAX_ENTRIES:
                expired = [k for k, (_, exp) in self._entries.items() if exp <= current_time]
                for k in expired:
                    self._entries.pop(k, None)
                if len(self._entries) >= REGION_HINT_MAX_ENTRIES:
                    self._entries.popitem(last=False)
            self._entries.pop(db_key, None)
            self._entries[db_key] = (origin, current_time + REGION_HINT_TTL_SECONDS)

    def evict(self, db_key: str, origin: str) -> None:
        if not self._entries:
            return
        with self._lock:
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
        host = self._base_host
        if host is None or self._base_scheme is None:
            return None
        if host.startswith(f"{region}."):
            return None
        return f"{self._base_scheme}://{region}.{host}{self._base_port}"


@dataclass(frozen=True, slots=True)
class CachedETagEntry:
    etag: str
    cache_control: str | None
    cdn_cache_control: str | None
    cache_tag: str | None
    payload_bytes: bytes


class ETagReadCache:
    __slots__ = ("_lock", "_max_entries", "_entries")

    def __init__(self, max_entries: int = 256) -> None:
        self._lock = threading.Lock()
        self._max_entries = max(0, max_entries)
        self._entries: OrderedDict[tuple[int, str], CachedETagEntry] = OrderedDict()

    @property
    def enabled(self) -> bool:
        return self._max_entries > 0

    def get(self, revision: int, url: str) -> CachedETagEntry | None:
        if self._max_entries <= 0 or not self._entries:
            return None
        key = (revision, url)
        with self._lock:
            entry = self._entries.get(key)
            if entry is not None:
                self._entries.move_to_end(key)
            return entry

    def put(self, revision: int, url: str, entry: CachedETagEntry) -> None:
        if self._max_entries <= 0:
            return
        key = (revision, url)
        with self._lock:
            self._entries[key] = entry
            self._entries.move_to_end(key)
            while len(self._entries) > self._max_entries:
                self._entries.popitem(last=False)

    def delete(self, revision: int, url: str) -> None:
        if not self._entries:
            return
        with self._lock:
            self._entries.pop((revision, url), None)

    def clear(self) -> None:
        if not self._entries:
            return
        with self._lock:
            self._entries.clear()


def _consume_task_exception(task: asyncio.Task[Any]) -> None:
    if not task.cancelled():
        task.exception()


@dataclass(slots=True)
class _PendingRead:
    task: asyncio.Task[Any]
    waiters: int = 0


class InFlightReads:
    __slots__ = ("_pending",)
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
            return result if entry.waiters == 1 else clone(result)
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
