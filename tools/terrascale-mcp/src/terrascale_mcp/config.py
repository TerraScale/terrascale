from __future__ import annotations

import math
import os
from collections.abc import Mapping, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from urllib.parse import urlparse

from terrascale.errors import TerraScaleError
from terrascale.paths import trim_trailing_slashes, validate_segment

DEFAULT_MAX_QUERY_LIMIT = 50
HARD_MAX_QUERY_LIMIT = 100
DEFAULT_MAX_BATCH_IDS = 50
HARD_MAX_BATCH_IDS = 100
DEFAULT_MAX_BULK_WRITE = 50
HARD_MAX_BULK_WRITE = 100
DEFAULT_MAX_OUTPUT_BYTES = 65536
HARD_MAX_OUTPUT_BYTES = 262144
DEFAULT_TIMEOUT_SECONDS = 15.0
HARD_MAX_TIMEOUT_SECONDS = 60.0
DEFAULT_ETAG_CACHE_SIZE = 256
HARD_MAX_ETAG_CACHE_SIZE = 1024


def _parse_bool(raw: str | None, default: bool) -> bool:
    if raw is None or not raw.strip():
        return default
    lowered = raw.strip().lower()
    if lowered in ("1", "true", "yes", "on"):
        return True
    if lowered in ("0", "false", "no", "off"):
        return False
    raise ValueError(f"Invalid boolean value: {raw!r}")


def _parse_bounded_int(name: str, raw: str | int | None, default: int, minimum: int, maximum: int) -> int:
    if raw is None or (isinstance(raw, str) and not raw.strip()):
        return default
    try:
        value = int(raw)
    except (TypeError, ValueError) as exc:
        raise ValueError(f"{name} must be an integer.") from exc
    if value < minimum or value > maximum:
        raise ValueError(f"{name} must be between {minimum} and {maximum}.")
    return value


def _parse_bounded_float(name: str, raw: str | float | None, default: float, minimum: float, maximum: float) -> float:
    if raw is None or (isinstance(raw, str) and not raw.strip()):
        return default
    try:
        value = float(raw)
    except (TypeError, ValueError) as exc:
        raise ValueError(f"{name} must be a number.") from exc
    if not math.isfinite(value) or value < minimum or value > maximum:
        raise ValueError(f"{name} must be a finite number between {minimum} and {maximum}.")
    return value


def _validate_trusted_url(raw: str | None) -> str:
    if not raw or not raw.strip():
        raise ValueError("TERRASCALE_URL (or --url) is required.")
    candidate = raw.strip()
    parsed = urlparse(candidate)
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        raise ValueError("TERRASCALE_URL must be a valid http:// or https:// URL.")
    if parsed.username is not None or parsed.password is not None:
        raise ValueError("TERRASCALE_URL must not embed credentials.")
    if parsed.query or parsed.fragment:
        raise ValueError("TERRASCALE_URL must not contain a query string or fragment.")
    return trim_trailing_slashes(candidate)


def _validate_identifier(label: str, raw: str | None) -> str:
    if not raw or not raw.strip():
        raise ValueError(f"{label} is required.")
    value = raw.strip()
    if value != raw or "/" in value:
        raise ValueError(f"{label} must be a single path segment without leading/trailing whitespace or '/'.")
    try:
        validate_segment(value)
    except TerraScaleError as exc:
        raise ValueError(f"{label} is invalid: {exc.message}") from exc
    return value


def _validate_optional_identifier(label: str, raw: str | None) -> str | None:
    if raw is None or not raw.strip():
        return None
    return _validate_identifier(label, raw.strip())


def _parse_allowed_collections(raw: str | Sequence[str] | None) -> frozenset[str] | None:
    if raw is None:
        return None
    if isinstance(raw, str):
        items = [part.strip() for part in raw.split(",") if part.strip()]
    else:
        items = [str(part).strip() for part in raw if str(part).strip()]
    if not items:
        return None
    return frozenset(_validate_identifier("allowed collection", item) for item in items)


def _read_secret_file(path: str) -> str:
    file_path = Path(path).expanduser()
    if not file_path.is_file():
        raise ValueError(f"API key file not found: {path}")
    content = file_path.read_text(encoding="utf-8").strip()
    if not content:
        raise ValueError("API key file is empty.")
    return content


@dataclass(frozen=True)
class TerraScaleMcpConfig:
    base_url: str
    database: str | None = None
    api_key: str | None = field(default=None, repr=False)
    token: str | None = field(default=None, repr=False)
    project_id: str | None = None
    read_only: bool = True
    allow_provisioning: bool = False
    allowed_collections: frozenset[str] | None = None
    max_query_limit: int = DEFAULT_MAX_QUERY_LIMIT
    max_batch_ids: int = DEFAULT_MAX_BATCH_IDS
    max_bulk_write: int = DEFAULT_MAX_BULK_WRITE
    max_output_bytes: int = DEFAULT_MAX_OUTPUT_BYTES
    timeout: float = DEFAULT_TIMEOUT_SECONDS
    etag_cache_size: int = DEFAULT_ETAG_CACHE_SIZE
    forward_bookmarks: bool = True

    def __post_init__(self) -> None:
        if not self.database and not self.project_id:
            raise ValueError("TERRASCALE_DATABASE (or --database) or TERRASCALE_PROJECT_ID (or --project-id) is required.")
        if not self.api_key and not self.token:
            raise ValueError("Explicit credential required: set TERRASCALE_API_KEY, TERRASCALE_TOKEN, or --api-key-file.")
        for secret in self.secrets():
            if "\r" in secret or "\n" in secret:
                raise ValueError("Configured credential contains invalid newline characters.")

    def secrets(self) -> tuple[str, ...]:
        values: list[str] = []
        if self.api_key:
            values.append(self.api_key)
        if self.token:
            values.append(self.token)
        return tuple(values)

    @classmethod
    def from_env_and_args(
        cls,
        *,
        env: Mapping[str, str] | None = None,
        url: str | None = None,
        database: str | None = None,
        project_id: str | None = None,
        api_key: str | None = None,
        api_key_file: str | None = None,
        allow_writes: bool | None = None,
        allow_provisioning: bool | None = None,
        allowed_collections: str | Sequence[str] | None = None,
        max_query_limit: int | None = None,
        max_batch_ids: int | None = None,
        max_bulk_write: int | None = None,
        max_output_bytes: int | None = None,
        timeout: float | None = None,
        etag_cache_size: int | None = None,
        forward_bookmarks: bool | None = None,
    ) -> TerraScaleMcpConfig:
        source = os.environ if env is None else env
        resolved_url = _validate_trusted_url(url if url is not None else source.get("TERRASCALE_URL"))
        resolved_db = _validate_optional_identifier(
            "TERRASCALE_DATABASE",
            database if database is not None else source.get("TERRASCALE_DATABASE"),
        )
        resolved_project = _validate_optional_identifier(
            "TERRASCALE_PROJECT_ID",
            project_id if project_id is not None else source.get("TERRASCALE_PROJECT_ID"),
        )
        if resolved_db is None and resolved_project is None:
            raise ValueError("TERRASCALE_DATABASE (or --database) or TERRASCALE_PROJECT_ID (or --project-id) is required.")
        resolved_api_key: str | None = None
        resolved_token: str | None = None
        if api_key is not None and api_key_file is not None:
            raise ValueError("Specify either --api-key or --api-key-file, not both.")
        if api_key is not None:
            stripped_key = api_key.strip()
            if not stripped_key:
                raise ValueError("Explicit API key must not be empty.")
            resolved_api_key = stripped_key
        elif api_key_file is not None:
            resolved_api_key = _read_secret_file(api_key_file)
        else:
            env_api_key = source.get("TERRASCALE_API_KEY", "").strip() or None
            env_token = source.get("TERRASCALE_TOKEN", "").strip() or None
            if env_api_key and env_token:
                raise ValueError(
                    "Both TERRASCALE_API_KEY and TERRASCALE_TOKEN are set. "
                    "Unset one or pass --api-key-file explicitly."
                )
            resolved_api_key = env_api_key
            resolved_token = env_token
        if allow_writes is not None:
            resolved_read_only = not allow_writes
        elif source.get("TERRASCALE_MCP_ALLOW_WRITES") is not None:
            resolved_read_only = not _parse_bool(source.get("TERRASCALE_MCP_ALLOW_WRITES"), False)
        elif source.get("TERRASCALE_MCP_READ_ONLY") is not None:
            resolved_read_only = _parse_bool(source.get("TERRASCALE_MCP_READ_ONLY"), True)
        else:
            resolved_read_only = True
        if allow_provisioning is not None:
            resolved_allow_provisioning = allow_provisioning
        elif source.get("TERRASCALE_MCP_ALLOW_PROVISIONING") is not None:
            resolved_allow_provisioning = _parse_bool(source.get("TERRASCALE_MCP_ALLOW_PROVISIONING"), False)
        else:
            resolved_allow_provisioning = False
        resolved_allowed = _parse_allowed_collections(
            allowed_collections if allowed_collections is not None else source.get("TERRASCALE_MCP_ALLOWED_COLLECTIONS")
        )
        resolved_query_limit = _parse_bounded_int(
            "max_query_limit",
            max_query_limit if max_query_limit is not None else source.get("TERRASCALE_MCP_MAX_QUERY_LIMIT"),
            DEFAULT_MAX_QUERY_LIMIT,
            1,
            HARD_MAX_QUERY_LIMIT,
        )
        resolved_batch_ids = _parse_bounded_int(
            "max_batch_ids",
            max_batch_ids if max_batch_ids is not None else source.get("TERRASCALE_MCP_MAX_BATCH_IDS"),
            DEFAULT_MAX_BATCH_IDS,
            1,
            HARD_MAX_BATCH_IDS,
        )
        resolved_bulk_write = _parse_bounded_int(
            "max_bulk_write",
            max_bulk_write if max_bulk_write is not None else source.get("TERRASCALE_MCP_MAX_BULK_WRITE"),
            DEFAULT_MAX_BULK_WRITE,
            1,
            HARD_MAX_BULK_WRITE,
        )
        resolved_output_bytes = _parse_bounded_int(
            "max_output_bytes",
            max_output_bytes if max_output_bytes is not None else source.get("TERRASCALE_MCP_MAX_OUTPUT_BYTES"),
            DEFAULT_MAX_OUTPUT_BYTES,
            1024,
            HARD_MAX_OUTPUT_BYTES,
        )
        resolved_timeout = _parse_bounded_float(
            "timeout",
            timeout if timeout is not None else source.get("TERRASCALE_MCP_TIMEOUT"),
            DEFAULT_TIMEOUT_SECONDS,
            0.5,
            HARD_MAX_TIMEOUT_SECONDS,
        )
        resolved_etag_cache = _parse_bounded_int(
            "etag_cache_size",
            etag_cache_size if etag_cache_size is not None else source.get("TERRASCALE_MCP_ETAG_CACHE_SIZE"),
            DEFAULT_ETAG_CACHE_SIZE,
            0,
            HARD_MAX_ETAG_CACHE_SIZE,
        )
        resolved_forward_bookmarks = (
            forward_bookmarks
            if forward_bookmarks is not None
            else _parse_bool(source.get("TERRASCALE_MCP_FORWARD_BOOKMARKS"), True)
        )
        return cls(
            base_url=resolved_url,
            database=resolved_db,
            api_key=resolved_api_key,
            token=resolved_token,
            project_id=resolved_project,
            read_only=resolved_read_only,
            allow_provisioning=resolved_allow_provisioning,
            allowed_collections=resolved_allowed,
            max_query_limit=resolved_query_limit,
            max_batch_ids=resolved_batch_ids,
            max_bulk_write=resolved_bulk_write,
            max_output_bytes=resolved_output_bytes,
            timeout=resolved_timeout,
            etag_cache_size=resolved_etag_cache,
            forward_bookmarks=resolved_forward_bookmarks,
        )
