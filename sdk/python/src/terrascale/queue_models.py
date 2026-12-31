from __future__ import annotations

import json
import re
from collections.abc import Callable, Mapping, Sequence
from dataclasses import dataclass
from datetime import datetime, timezone
from typing import Any

from .errors import TerraScaleError

CODE_LEASE_LOST = "lease_lost"
MAX_QUEUE_BATCH = 250
MAX_QUEUE_RECEIVE = 250
MAX_TOPIC_BATCH = 100
MAX_QUEUE_PRIORITY = 9
MAX_QUEUE_EXPIRY_MS = 14 * 86_400_000
MAX_QUEUE_ACK_BATCH = 250
MAX_QUEUE_BODY_BYTES = 256 * 1024
MAX_QUEUE_WAIT_MS = 30_000
MAX_VISIBILITY_SECONDS = 3600
MAX_QUEUE_ATTEMPTS = 100
MAX_QUEUE_DELAY_MS = 7 * 86_400_000
MAX_QUEUE_ERROR_LENGTH = 2000
MAX_QUEUE_REPLAY_IDS = 100
MAX_QUEUE_LIST_LIMIT = 100
MAX_QUEUE_BROWSE_LIMIT = 100
MAX_RESOURCE_NAME_LENGTH = 96
DEFAULT_QUEUE_VISIBILITY_SECONDS = 30
DEFAULT_CONSUME_WAIT_MS = 20_000
RECEIVE_TIMEOUT_MARGIN_SECONDS = 10.0

QUEUE_MESSAGE_STATES: frozenset[str] = frozenset({"ready", "delayed", "in_flight", "dead"})
QUEUE_PURGE_STATES: frozenset[str] = frozenset({"ready", "delayed", "dead"})
QUEUE_METRICS_RANGES: frozenset[str] = frozenset({"1h", "24h", "7d", "30d"})
PROJECT_QUEUE_SORTS: frozenset[str] = frozenset({"problems", "depth", "throughput", "failures", "name"})

_RESOURCE_NAME_RE = re.compile(r"^[A-Za-z0-9_:-]{1,96}$")


def _invalid(message: str, code: str = "validation_error") -> TerraScaleError:
    return TerraScaleError("invalid", code, message)


def validate_queue_name(name: str) -> str:
    if not isinstance(name, str) or not _RESOURCE_NAME_RE.match(name):
        raise _invalid(
            f"Invalid queue name {name!r}: use 1 to {MAX_RESOURCE_NAME_LENGTH} letters, digits, '_', ':' or '-'.",
            "invalid_name",
        )
    return name


def check_int_range(name: str, value: int | None, minimum: int, maximum: int) -> None:
    if value is None:
        return
    if isinstance(value, bool) or not isinstance(value, int) or value < minimum or value > maximum:
        raise _invalid(f"{name} must be an integer from {minimum} to {maximum}.")


def _format_deliver_at(value: str | datetime) -> str:
    if isinstance(value, datetime):
        if value.tzinfo is None:
            return value.replace(tzinfo=timezone.utc).isoformat().replace("+00:00", "Z")
        return value.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")
    if isinstance(value, str) and value.strip():
        candidate = value.strip()
        parsed_input = candidate[:-1] + "+00:00" if candidate.endswith("Z") else candidate
        try:
            dt = datetime.fromisoformat(parsed_input)
        except ValueError as exc:
            raise _invalid("deliver_at must be a valid ISO-8601 timestamp.") from exc
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=timezone.utc)
        return dt.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")
    raise _invalid("deliver_at must be a valid ISO-8601 timestamp.")


def _compact_encoder() -> Callable[[Any], str]:
    encoder = json.JSONEncoder(separators=(",", ":"), ensure_ascii=False, allow_nan=False)
    make = getattr(json.encoder, "c_make_encoder", None)
    if make is None:
        return encoder.encode
    try:
        chunks = make(None, encoder.default, json.encoder.encode_basestring, None, ":", ",", False, False, False)
        if "".join(chunks({"a": [1, None, "b"]}, 0)) != '{"a":[1,null,"b"]}':
            return encoder.encode
    except (TypeError, ValueError):
        return encoder.encode

    def encode(value: Any) -> str:
        return "".join(chunks(value, 0)) if type(value) is dict else encoder.encode(value)

    return encode


_encode_compact = _compact_encoder()


def encode_json_bytes(value: Any, label: str = "Queue message body") -> bytes:
    try:
        return _encode_compact(value).encode("utf-8")
    except (TypeError, ValueError, RecursionError) as exc:
        raise _invalid(f"{label} must be JSON-serializable: {exc}", "invalid_document") from exc


def validate_send_options(
    *,
    delay_ms: int | None = None,
    deliver_at: str | datetime | None = None,
    deduplication_id: str | None = None,
    group: str | None = None,
    tenant: str | None = None,
    on_duplicate: str | None = None,
    priority: int | None = None,
    expires_in_ms: int | None = None,
) -> dict[str, Any]:
    extras: dict[str, Any] = {}
    if delay_ms is not None:
        if isinstance(delay_ms, bool) or not isinstance(delay_ms, int) or delay_ms < 0 or delay_ms > MAX_QUEUE_DELAY_MS:
            raise _invalid(f"delay_ms must be an integer from 0 to {MAX_QUEUE_DELAY_MS}.")
        if deliver_at is not None:
            raise _invalid("Pass delay_ms or deliver_at, not both.")
        extras["delayMs"] = delay_ms
    if deliver_at is not None:
        extras["deliverAt"] = _format_deliver_at(deliver_at)
    if deduplication_id is not None:
        if not isinstance(deduplication_id, str) or deduplication_id == "":
            raise _invalid("deduplication_id must not be empty.")
        extras["deduplicationId"] = deduplication_id
    if group is not None:
        if not isinstance(group, str) or group == "":
            raise _invalid("group must not be empty.")
        extras["group"] = group
    if tenant is not None:
        if not isinstance(tenant, str) or tenant == "":
            raise _invalid("tenant must not be empty.")
        extras["tenant"] = tenant
    if on_duplicate is not None:
        if on_duplicate not in ("ignore", "replace"):
            raise _invalid("on_duplicate must be 'ignore' or 'replace'.")
        if on_duplicate == "replace" and deduplication_id is None:
            raise _invalid("on_duplicate 'replace' needs a deduplication_id.")
        extras["onDuplicate"] = on_duplicate
    if priority is not None:
        check_int_range("priority", priority, 0, MAX_QUEUE_PRIORITY)
        if priority > 0 and (group is not None or tenant is not None):
            raise _invalid("A message with a group or tenant cannot have a priority.")
        extras["priority"] = priority
    if expires_in_ms is not None:
        check_int_range("expires_in_ms", expires_in_ms, 1_000, MAX_QUEUE_EXPIRY_MS)
        extras["expiresInMs"] = expires_in_ms
    return extras


def encode_send_payload_bytes(
    body: Any,
    *,
    delay_ms: int | None = None,
    deliver_at: str | datetime | None = None,
    deduplication_id: str | None = None,
    group: str | None = None,
    tenant: str | None = None,
    on_duplicate: str | None = None,
    priority: int | None = None,
    expires_in_ms: int | None = None,
) -> bytes:
    body_bytes = encode_json_bytes(body)
    if len(body_bytes) > MAX_QUEUE_BODY_BYTES:
        raise _invalid(
            f"Queue message body is {len(body_bytes)} bytes; the limit is {MAX_QUEUE_BODY_BYTES}.",
            "payload_too_large",
        )
    if (
        deduplication_id is None and group is None and tenant is None and delay_ms is None and priority is None
        and deliver_at is None and expires_in_ms is None and on_duplicate is None
    ):
        return b'{"body":' + body_bytes + b"}"
    extras = validate_send_options(
        delay_ms=delay_ms,
        deliver_at=deliver_at,
        deduplication_id=deduplication_id,
        group=group,
        tenant=tenant,
        on_duplicate=on_duplicate,
        priority=priority,
        expires_in_ms=expires_in_ms,
    )
    if not extras:
        return b'{"body":' + body_bytes + b"}"
    tail = encode_json_bytes(extras, "Queue send options")
    return b'{"body":' + body_bytes + b"," + tail[1:]


def build_send_payload(
    body: Any,
    *,
    delay_ms: int | None = None,
    deliver_at: str | datetime | None = None,
    deduplication_id: str | None = None,
    group: str | None = None,
    tenant: str | None = None,
    on_duplicate: str | None = None,
    priority: int | None = None,
    expires_in_ms: int | None = None,
) -> dict[str, Any]:
    body_bytes = encode_json_bytes(body)
    if len(body_bytes) > MAX_QUEUE_BODY_BYTES:
        raise _invalid(
            f"Queue message body is {len(body_bytes)} bytes; the limit is {MAX_QUEUE_BODY_BYTES}.",
            "payload_too_large",
        )
    payload: dict[str, Any] = {"body": body}
    payload.update(
        validate_send_options(
            delay_ms=delay_ms,
            deliver_at=deliver_at,
            deduplication_id=deduplication_id,
            group=group,
            tenant=tenant,
            on_duplicate=on_duplicate,
            priority=priority,
            expires_in_ms=expires_in_ms,
        )
    )
    return payload


def _first_present(mapping: Mapping[str, Any], primary: str, fallback: str) -> Any:
    value = mapping.get(primary)
    return value if value is not None else mapping.get(fallback)


def extract_send_item(item: QueueSendItem | Mapping[str, Any]) -> bytes:
    if isinstance(item, QueueSendItem):
        return encode_send_payload_bytes(
            item.body,
            delay_ms=item.delay_ms,
            deliver_at=item.deliver_at,
            deduplication_id=item.deduplication_id,
            group=item.group,
            tenant=item.tenant,
            on_duplicate=item.on_duplicate,
            priority=item.priority,
            expires_in_ms=item.expires_in_ms,
        )
    if isinstance(item, Mapping):
        if "body" not in item:
            raise _invalid("Each queue batch message must include a 'body' field.")
        if len(item) == 1:
            return encode_send_payload_bytes(item["body"])
        return encode_send_payload_bytes(
            item["body"],
            delay_ms=_first_present(item, "delay_ms", "delayMs"),
            deliver_at=_first_present(item, "deliver_at", "deliverAt"),
            deduplication_id=_first_present(item, "deduplication_id", "deduplicationId"),
            group=item.get("group"),
            tenant=item.get("tenant"),
            on_duplicate=_first_present(item, "on_duplicate", "onDuplicate"),
            priority=item.get("priority"),
            expires_in_ms=_first_present(item, "expires_in_ms", "expiresInMs"),
        )
    raise _invalid("Each queue batch message must be a QueueSendItem or mapping with a 'body' key.")


_SAFE_ASCII_RE = re.compile(r'^[A-Za-z0-9_.:-]+$')


def encode_ack_single_bytes(msg_id: str, msg_lease: str) -> bytes:
    if _SAFE_ASCII_RE.match(msg_id) and _SAFE_ASCII_RE.match(msg_lease):
        return f'{{"id":"{msg_id}","lease":"{msg_lease}"}}'.encode("ascii")
    return json.dumps({"id": msg_id, "lease": msg_lease}, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def encode_ack_pairs_bytes(pairs: Sequence[tuple[str, str]]) -> bytes:
    parts = [encode_ack_single_bytes(msg_id, msg_lease) for msg_id, msg_lease in pairs]
    return b'{"messages":[' + b",".join(parts) + b"]}"


def build_config_payload(
    max_attempts: int | None = None,
    visibility_seconds: int | None = None,
    *,
    paused: bool | None = None,
    deduplication_seconds: int | None = None,
    content_deduplication: bool | None = None,
    drop_expired: bool | None = None,
    max_in_flight: int | None = None,
    rate_limit: QueueRateLimit | None = None,
) -> dict[str, Any]:
    check_int_range("max_attempts", max_attempts, 1, MAX_QUEUE_ATTEMPTS)
    check_int_range("visibility_seconds", visibility_seconds, 1, MAX_VISIBILITY_SECONDS)
    check_int_range("deduplication_seconds", deduplication_seconds, 1, 604_800)
    check_int_range("max_in_flight", max_in_flight, 0, 100_000)
    if rate_limit is not None:
        check_int_range("rate_limit.messages", rate_limit.messages, 0, 1_000_000)
        check_int_range("rate_limit.seconds", rate_limit.seconds, 1, 3_600)
    body = {
        "maxAttempts": max_attempts,
        "visibilitySeconds": visibility_seconds,
        "paused": paused,
        "deduplicationSeconds": deduplication_seconds,
        "contentDeduplication": content_deduplication,
        "dropExpired": drop_expired,
        "maxInFlight": max_in_flight,
        "rateLimit": None if rate_limit is None else rate_limit.to_dict(),
    }
    return {key: value for key, value in body.items() if value is not None}


def build_purge_dead_payload(older_than_seconds: int, limit: int | None) -> dict[str, Any]:
    check_int_range("older_than_seconds", older_than_seconds, 1, 366 * 86_400)
    check_int_range("limit", limit, 1, 100_000)
    body: dict[str, Any] = {"state": "dead", "olderThanSeconds": older_than_seconds}
    if limit is not None:
        body["limit"] = limit
    return body


def build_receive_payload(
    limit: int | None,
    wait_ms: int | None,
    visibility_seconds: int | None,
) -> dict[str, Any]:
    check_int_range("limit", limit, 1, MAX_QUEUE_RECEIVE)
    check_int_range("wait_ms", wait_ms, 0, MAX_QUEUE_WAIT_MS)
    check_int_range("visibility_seconds", visibility_seconds, 1, MAX_VISIBILITY_SECONDS)
    body: dict[str, Any] = {}
    if limit is not None:
        body["limit"] = limit
    if wait_ms is not None:
        body["waitMs"] = wait_ms
    if visibility_seconds is not None:
        body["visibilitySeconds"] = visibility_seconds
    return body


def build_replay_payload(
    message_id: str | None,
    message_ids: Sequence[str] | None,
    replay_all: bool,
) -> dict[str, Any]:
    modes = (1 if message_id is not None else 0) + (1 if message_ids is not None else 0) + (1 if replay_all else 0)
    if modes != 1:
        raise _invalid("Supply exactly one of id, ids or all=True.")
    if message_id is not None:
        if not isinstance(message_id, str) or message_id == "":
            raise _invalid("Message id must not be empty.")
        return {"id": message_id}
    if message_ids is not None:
        ids = list(message_ids)
        if not ids or len(ids) > MAX_QUEUE_REPLAY_IDS:
            raise _invalid(f"ids must contain 1 to {MAX_QUEUE_REPLAY_IDS} message IDs.")
        if any(not isinstance(item, str) or item == "" for item in ids):
            raise _invalid("Each message id in ids must be a non-empty string.")
        return {"ids": ids}
    return {"all": True}


def extract_lease_pair(
    message: str | QueueLeaseRef | QueueDelivery | Mapping[str, Any] | tuple[str, str],
    lease: str | None = None,
) -> tuple[str, str]:
    if lease is not None:
        if not isinstance(message, str) or message == "" or not isinstance(lease, str) or lease == "":
            raise _invalid("A queue message id and lease are required.")
        return message, lease
    if isinstance(message, tuple) and len(message) == 2:
        msg_id, msg_lease = message
    elif isinstance(message, Mapping):
        msg_id = message.get("id")
        msg_lease = message.get("lease")
    elif hasattr(message, "id") and hasattr(message, "lease"):
        msg_id = message.id
        msg_lease = message.lease
    else:
        raise _invalid("A queue message id and lease are required.")
    if not isinstance(msg_id, str) or msg_id == "" or not isinstance(msg_lease, str) or msg_lease == "":
        raise _invalid("A queue message id and lease are required.")
    return msg_id, msg_lease


def parse_iso_timestamp(value: str | None) -> float | None:
    if not value:
        return None
    normalized = value[:-1] + "+00:00" if value.endswith("Z") else value
    try:
        dt = datetime.fromisoformat(normalized)
    except ValueError:
        return None
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    return dt.timestamp()


def truncate_error_text(text: str) -> str:
    if len(text) <= MAX_QUEUE_ERROR_LENGTH:
        return text
    return text[:MAX_QUEUE_ERROR_LENGTH]


def _rate_limit(value: Any) -> QueueRateLimit | None:
    return QueueRateLimit(int(value["messages"]), int(value.get("seconds", 1))) if isinstance(value, Mapping) else None


def _opt_str(value: Any) -> str | None:
    return value if isinstance(value, str) and value else None


@dataclass(frozen=True, slots=True)
class QueueSendItem:
    body: Any
    delay_ms: int | None = None
    deliver_at: str | datetime | None = None
    deduplication_id: str | None = None
    group: str | None = None
    on_duplicate: str | None = None
    priority: int | None = None
    expires_in_ms: int | None = None
    tenant: str | None = None


@dataclass(frozen=True, slots=True)
class QueueRateLimit:
    messages: int
    seconds: int = 1

    def to_dict(self) -> dict[str, int]:
        return {"messages": self.messages, "seconds": self.seconds}


@dataclass(frozen=True, slots=True)
class QueueLeaseRef:
    id: str
    lease: str

    def to_dict(self) -> dict[str, str]:
        return {"id": self.id, "lease": self.lease}


@dataclass(frozen=True, slots=True)
class QueueStats:
    name: str
    ready: int
    delayed: int
    in_flight: int
    dead: int
    expired_leases: int
    max_attempts: int
    visibility_seconds: int
    enqueued: int
    acknowledged: int
    oldest_ready_at: str | None = None
    oldest_expired_lease_at: str | None = None
    last_received_at: str | None = None
    paused: bool = False
    deduplication_seconds: int = 86_400
    content_deduplication: bool = False
    max_in_flight: int | None = None
    rate_limit: QueueRateLimit | None = None
    topics: tuple[tuple[str, Any], ...] = ()
    drop_expired: bool = False
    dead_reasons: Mapping[str, int] | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueStats:
        return cls(
            name=str(raw.get("name", "")),
            ready=int(raw.get("ready", 0)),
            delayed=int(raw.get("delayed", 0)),
            in_flight=int(raw.get("inFlight", 0)),
            dead=int(raw.get("dead", 0)),
            expired_leases=int(raw.get("expiredLeases", 0)),
            max_attempts=int(raw.get("maxAttempts", 0)),
            visibility_seconds=int(raw.get("visibilitySeconds", DEFAULT_QUEUE_VISIBILITY_SECONDS)),
            enqueued=int(raw.get("enqueued", 0)),
            acknowledged=int(raw.get("acknowledged", 0)),
            oldest_ready_at=_opt_str(raw.get("oldestReadyAt")),
            oldest_expired_lease_at=_opt_str(raw.get("oldestExpiredLeaseAt")),
            last_received_at=_opt_str(raw.get("lastReceivedAt")),
            paused=raw.get("paused") is True,
            deduplication_seconds=int(raw.get("deduplicationSeconds") or 86_400),
            content_deduplication=raw.get("contentDeduplication") is True,
            max_in_flight=raw.get("maxInFlight"),
            rate_limit=_rate_limit(raw.get("rateLimit")),
            topics=tuple((str(item["topic"]), item.get("filter")) for item in raw.get("topics") or ()),
            drop_expired=raw.get("dropExpired") is True,
            dead_reasons=None if raw.get("deadReasons") is None else {str(key): int(value) for key, value in raw["deadReasons"].items()},
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "name": self.name,
            "ready": self.ready,
            "delayed": self.delayed,
            "inFlight": self.in_flight,
            "dead": self.dead,
            "expiredLeases": self.expired_leases,
            "maxAttempts": self.max_attempts,
            "visibilitySeconds": self.visibility_seconds,
            "enqueued": self.enqueued,
            "acknowledged": self.acknowledged,
        }
        if self.oldest_ready_at is not None:
            out["oldestReadyAt"] = self.oldest_ready_at
        if self.oldest_expired_lease_at is not None:
            out["oldestExpiredLeaseAt"] = self.oldest_expired_lease_at
        if self.last_received_at is not None:
            out["lastReceivedAt"] = self.last_received_at
        out["paused"] = self.paused
        out["deduplicationSeconds"] = self.deduplication_seconds
        out["contentDeduplication"] = self.content_deduplication
        out["dropExpired"] = self.drop_expired
        if self.dead_reasons is not None:
            out["deadReasons"] = dict(self.dead_reasons)
        if self.max_in_flight is not None:
            out["maxInFlight"] = self.max_in_flight
        if self.rate_limit is not None:
            out["rateLimit"] = self.rate_limit.to_dict()
        if self.topics:
            out["topics"] = [{"topic": topic} if wanted is None else {"topic": topic, "filter": wanted} for topic, wanted in self.topics]
        return out


@dataclass(frozen=True, slots=True)
class QueueListPage:
    queues: list[QueueStats]
    next_cursor: str | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueListPage:
        raw_queues = raw.get("queues")
        if not isinstance(raw_queues, list):
            raise TerraScaleError("parse", "parse_error", 'Expected a JSON object with a "queues" array.')
        return cls(
            queues=[QueueStats.from_dict(item) for item in raw_queues if isinstance(item, Mapping)],
            next_cursor=_opt_str(raw.get("nextCursor")),
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {"queues": [q.to_dict() for q in self.queues]}
        if self.next_cursor is not None:
            out["nextCursor"] = self.next_cursor
        return out


@dataclass(frozen=True, slots=True)
class QueueSent:
    id: str
    duplicate: bool
    replaced: str | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueSent:
        return cls(id=str(raw.get("id", "")), duplicate=bool(raw.get("duplicate", False)), replaced=_opt_str(raw.get("replaced")))

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {"id": self.id, "duplicate": self.duplicate}
        if self.replaced is not None:
            out["replaced"] = self.replaced
        return out


@dataclass(frozen=True, slots=True)
class QueueDelivery:
    id: str
    body: Any
    attempt: int
    enqueued_at: str
    lease: str
    expires_at: str
    group: str | None = None
    tenant: str | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueDelivery:
        return cls(
            id=str(raw.get("id", "")),
            body=raw.get("body"),
            attempt=int(raw.get("attempt", 0)),
            enqueued_at=str(raw.get("enqueuedAt", "")),
            lease=str(raw.get("lease", "")),
            expires_at=str(raw.get("expiresAt", "")),
            group=_opt_str(raw.get("group")),
            tenant=_opt_str(raw.get("tenant")),
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "id": self.id,
            "body": self.body,
            "attempt": self.attempt,
            "enqueuedAt": self.enqueued_at,
            "lease": self.lease,
            "expiresAt": self.expires_at,
        }
        if self.group is not None:
            out["group"] = self.group
        if self.tenant is not None:
            out["tenant"] = self.tenant
        return out


@dataclass(frozen=True, slots=True)
class QueueMutation:
    id: str
    expires_at: str | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueMutation:
        return cls(id=str(raw.get("id", "")), expires_at=_opt_str(raw.get("expiresAt")))

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {"id": self.id}
        if self.expires_at is not None:
            out["expiresAt"] = self.expires_at
        return out


@dataclass(frozen=True, slots=True)
class QueueReleaseResult:
    released: int
    lost: list[str]

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueReleaseResult:
        lost = raw.get("lost")
        return cls(released=int(raw.get("released", 0)), lost=[str(item) for item in lost] if isinstance(lost, list) else [])


@dataclass(frozen=True, slots=True)
class QueueAckBatchResult:
    acknowledged: int
    lost: list[str]

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueAckBatchResult:
        raw_lost = raw.get("lost")
        return cls(
            acknowledged=int(raw.get("acknowledged", 0)),
            lost=[str(item) for item in raw_lost] if isinstance(raw_lost, list) else [],
        )

    def to_dict(self) -> dict[str, Any]:
        return {"acknowledged": self.acknowledged, "lost": list(self.lost)}


@dataclass(frozen=True, slots=True)
class QueueMessageInfo:
    id: str
    body: Any
    state: str
    attempt: int
    enqueued_at: str
    group: str | None = None
    due_at: str | None = None
    expires_at: str | None = None
    last_error: str | None = None
    dead_reason: str | None = None
    tenant: str | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueMessageInfo:
        return cls(
            id=str(raw.get("id", "")),
            body=raw.get("body"),
            state=str(raw.get("state", "")),
            attempt=int(raw.get("attempt", 0)),
            enqueued_at=str(raw.get("enqueuedAt", "")),
            group=_opt_str(raw.get("group")),
            tenant=_opt_str(raw.get("tenant")),
            due_at=_opt_str(raw.get("dueAt")),
            expires_at=_opt_str(raw.get("expiresAt")),
            last_error=_opt_str(raw.get("lastError")),
            dead_reason=_opt_str(raw.get("deadReason")),
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {
            "id": self.id,
            "body": self.body,
            "state": self.state,
            "attempt": self.attempt,
            "enqueuedAt": self.enqueued_at,
        }
        if self.group is not None:
            out["group"] = self.group
        if self.tenant is not None:
            out["tenant"] = self.tenant
        if self.due_at is not None:
            out["dueAt"] = self.due_at
        if self.expires_at is not None:
            out["expiresAt"] = self.expires_at
        if self.last_error is not None:
            out["lastError"] = self.last_error
        if self.dead_reason is not None:
            out["deadReason"] = self.dead_reason
        return out


@dataclass(frozen=True, slots=True)
class QueueMessagesPage:
    messages: list[QueueMessageInfo]
    next_cursor: str | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueMessagesPage:
        raw_messages = raw.get("messages")
        if not isinstance(raw_messages, list):
            raise TerraScaleError("parse", "parse_error", 'Expected a JSON object with a "messages" array.')
        return cls(
            messages=[QueueMessageInfo.from_dict(item) for item in raw_messages if isinstance(item, Mapping)],
            next_cursor=_opt_str(raw.get("nextCursor")),
        )

    def to_dict(self) -> dict[str, Any]:
        out: dict[str, Any] = {"messages": [m.to_dict() for m in self.messages]}
        if self.next_cursor is not None:
            out["nextCursor"] = self.next_cursor
        return out


@dataclass(frozen=True, slots=True)
class QueueReplayResult:
    replayed: int
    not_found: list[str]

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueReplayResult:
        raw_missing = raw.get("notFound")
        return cls(
            replayed=int(raw.get("replayed", 0)),
            not_found=[str(item) for item in raw_missing] if isinstance(raw_missing, list) else [],
        )

    def to_dict(self) -> dict[str, Any]:
        return {"replayed": self.replayed, "notFound": list(self.not_found)}


@dataclass(frozen=True, slots=True)
class QueuePurgeResult:
    purged: int
    more: bool = False

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueuePurgeResult:
        return cls(purged=int(raw.get("purged", 0)), more=raw.get("more") is True)

    def to_dict(self) -> dict[str, Any]:
        return {"purged": self.purged, "more": True} if self.more else {"purged": self.purged}


@dataclass(frozen=True, slots=True)
class QueueDeletedResult:
    name: str
    deleted: bool
    deleted_messages: int

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueDeletedResult:
        return cls(
            name=str(raw.get("name", "")),
            deleted=bool(raw.get("deleted", False)),
            deleted_messages=int(raw.get("deletedMessages", 0)),
        )

    def to_dict(self) -> dict[str, Any]:
        return {
            "name": self.name,
            "deleted": self.deleted,
            "deletedMessages": self.deleted_messages,
        }


@dataclass(frozen=True, slots=True)
class QueueConsumeSummary:
    received: int
    acknowledged: int
    retried: int
    failed: int
    lease_lost: int

    def to_dict(self) -> dict[str, int]:
        return {
            "received": self.received,
            "acknowledged": self.acknowledged,
            "retried": self.retried,
            "failed": self.failed,
            "leaseLost": self.lease_lost,
        }


@dataclass(frozen=True, slots=True)
class QueueImportResult:
    queues: int
    messages_imported: int
    messages_skipped: int
    dedup_keys_imported: int
    dedup_keys_skipped: int

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueImportResult:
        return cls(
            queues=int(raw["queues"]),
            messages_imported=int(raw["messagesImported"]),
            messages_skipped=int(raw["messagesSkipped"]),
            dedup_keys_imported=int(raw["dedupKeysImported"]),
            dedup_keys_skipped=int(raw["dedupKeysSkipped"]),
        )

    def to_dict(self) -> dict[str, Any]:
        return {
            "queues": self.queues,
            "messagesImported": self.messages_imported,
            "messagesSkipped": self.messages_skipped,
            "dedupKeysImported": self.dedup_keys_imported,
            "dedupKeysSkipped": self.dedup_keys_skipped,
        }
