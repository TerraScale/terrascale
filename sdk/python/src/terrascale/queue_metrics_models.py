from __future__ import annotations

from collections.abc import Mapping
from dataclasses import dataclass
from typing import Any

from .errors import TerraScaleError


def _opt_str(value: Any) -> str | None:
    return value if isinstance(value, str) and value else None


def _opt_float(value: Any) -> float | None:
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        return float(value)
    return None


def _opt_int(value: Any) -> int | None:
    if isinstance(value, int) and not isinstance(value, bool):
        return value
    return None


@dataclass(frozen=True, slots=True)
class QueuePercentiles:
    samples: int
    p50_ms: float | None = None
    p95_ms: float | None = None
    p99_ms: float | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any] | None) -> QueuePercentiles:
        if not isinstance(raw, Mapping):
            return cls(samples=0)
        return cls(
            samples=int(raw.get("samples", 0)),
            p50_ms=_opt_float(raw.get("p50Ms")),
            p95_ms=_opt_float(raw.get("p95Ms")),
            p99_ms=_opt_float(raw.get("p99Ms")),
        )


@dataclass(frozen=True, slots=True)
class QueueMetricTotals:
    sent: int
    received: int
    acknowledged: int
    retried: int
    leases_expired: int
    dead_lettered: int
    replayed: int
    purged: int
    bytes_sent: int
    wait_ms: QueuePercentiles
    process_ms: QueuePercentiles

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any] | None) -> QueueMetricTotals:
        data = raw if isinstance(raw, Mapping) else {}
        return cls(
            sent=int(data.get("sent", 0)),
            received=int(data.get("received", 0)),
            acknowledged=int(data.get("acknowledged", 0)),
            retried=int(data.get("retried", 0)),
            leases_expired=int(data.get("leasesExpired", 0)),
            dead_lettered=int(data.get("deadLettered", 0)),
            replayed=int(data.get("replayed", 0)),
            purged=int(data.get("purged", 0)),
            bytes_sent=int(data.get("bytesSent", 0)),
            wait_ms=QueuePercentiles.from_dict(data.get("waitMs")),
            process_ms=QueuePercentiles.from_dict(data.get("processMs")),
        )


@dataclass(frozen=True, slots=True)
class QueueMetricsSeriesPoint:
    bucket_start: str
    sent: int
    received: int
    acknowledged: int
    retried: int
    leases_expired: int
    dead_lettered: int
    replayed: int
    purged: int
    bytes_sent: int
    ready: int
    delayed: int
    in_flight: int
    dead: int
    wait_ms: QueuePercentiles
    process_ms: QueuePercentiles
    oldest_ready_age_ms: int | None = None
    last_received_at: str | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueMetricsSeriesPoint:
        return cls(
            bucket_start=str(raw.get("bucketStart", "")),
            sent=int(raw.get("sent", 0)),
            received=int(raw.get("received", 0)),
            acknowledged=int(raw.get("acknowledged", 0)),
            retried=int(raw.get("retried", 0)),
            leases_expired=int(raw.get("leasesExpired", 0)),
            dead_lettered=int(raw.get("deadLettered", 0)),
            replayed=int(raw.get("replayed", 0)),
            purged=int(raw.get("purged", 0)),
            bytes_sent=int(raw.get("bytesSent", 0)),
            ready=int(raw.get("ready", 0)),
            delayed=int(raw.get("delayed", 0)),
            in_flight=int(raw.get("inFlight", 0)),
            dead=int(raw.get("dead", 0)),
            oldest_ready_age_ms=_opt_int(raw.get("oldestReadyAgeMs")),
            last_received_at=_opt_str(raw.get("lastReceivedAt")),
            wait_ms=QueuePercentiles.from_dict(raw.get("waitMs")),
            process_ms=QueuePercentiles.from_dict(raw.get("processMs")),
        )


@dataclass(frozen=True, slots=True)
class QueueRankingItem:
    database: str
    name: str
    sent: int
    acknowledged: int
    retried: int
    leases_expired: int
    dead_lettered: int
    bytes_sent: int
    ready: int
    dead: int
    wait_p95_ms: float | None = None
    process_p95_ms: float | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueRankingItem:
        return cls(
            database=str(raw.get("database", "")),
            name=str(raw.get("name", "")),
            sent=int(raw.get("sent", 0)),
            acknowledged=int(raw.get("acknowledged", 0)),
            retried=int(raw.get("retried", 0)),
            leases_expired=int(raw.get("leasesExpired", 0)),
            dead_lettered=int(raw.get("deadLettered", 0)),
            bytes_sent=int(raw.get("bytesSent", 0)),
            wait_p95_ms=_opt_float(raw.get("waitP95Ms")),
            process_p95_ms=_opt_float(raw.get("processP95Ms")),
            ready=int(raw.get("ready", 0)),
            dead=int(raw.get("dead", 0)),
        )


@dataclass(frozen=True, slots=True)
class ProjectQueueEntry:
    database: str
    name: str
    ready: int
    delayed: int
    in_flight: int
    dead: int
    sent_24h: int
    received_24h: int
    acknowledged_24h: int
    retried_24h: int
    leases_expired_24h: int
    dead_lettered_24h: int
    replayed_24h: int
    purged_24h: int
    bytes_sent_24h: int
    observed_at: str
    oldest_ready_age_ms: int | None = None
    last_received_at: str | None = None
    wait_p95_ms: float | None = None
    process_p95_ms: float | None = None
    sent_hourly_24h: list[int] | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> ProjectQueueEntry:
        hourly = raw.get("sentHourly24h")
        return cls(
            database=str(raw.get("database", "")),
            name=str(raw.get("name", "")),
            ready=int(raw.get("ready", 0)),
            delayed=int(raw.get("delayed", 0)),
            in_flight=int(raw.get("inFlight", 0)),
            dead=int(raw.get("dead", 0)),
            oldest_ready_age_ms=_opt_int(raw.get("oldestReadyAgeMs")),
            last_received_at=_opt_str(raw.get("lastReceivedAt")),
            sent_24h=int(raw.get("sent24h", 0)),
            received_24h=int(raw.get("received24h", 0)),
            acknowledged_24h=int(raw.get("acknowledged24h", 0)),
            retried_24h=int(raw.get("retried24h", 0)),
            leases_expired_24h=int(raw.get("leasesExpired24h", 0)),
            dead_lettered_24h=int(raw.get("deadLettered24h", 0)),
            replayed_24h=int(raw.get("replayed24h", 0)),
            purged_24h=int(raw.get("purged24h", 0)),
            bytes_sent_24h=int(raw.get("bytesSent24h", 0)),
            wait_p95_ms=_opt_float(raw.get("waitP95Ms")),
            process_p95_ms=_opt_float(raw.get("processP95Ms")),
            observed_at=str(raw.get("observedAt", "")),
            sent_hourly_24h=[int(x) for x in hourly] if isinstance(hourly, list) else None,
        )


@dataclass(frozen=True, slots=True)
class ProjectQueuesPage:
    project_id: str
    queues: list[ProjectQueueEntry]
    next_cursor: str | None = None
    observed_at: str | None = None
    coverage: dict[str, Any] | None = None
    other: dict[str, Any] | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> ProjectQueuesPage:
        raw_queues = raw.get("queues")
        if not isinstance(raw_queues, list):
            raise TerraScaleError("parse", "parse_error", 'Expected a JSON object with a "queues" array.')
        return cls(
            project_id=str(raw.get("projectId", "")),
            queues=[ProjectQueueEntry.from_dict(item) for item in raw_queues if isinstance(item, Mapping)],
            next_cursor=_opt_str(raw.get("nextCursor")),
            observed_at=_opt_str(raw.get("observedAt")),
            coverage=dict(raw["coverage"]) if isinstance(raw.get("coverage"), Mapping) else None,
            other=dict(raw["other"]) if isinstance(raw.get("other"), Mapping) else None,
        )


@dataclass(frozen=True, slots=True)
class ProjectQueueMetrics:
    project_id: str
    range: str
    totals: QueueMetricTotals
    previous_totals: QueueMetricTotals
    series: list[QueueMetricsSeriesPoint]
    top_by_volume: list[QueueRankingItem]
    top_by_failures: list[QueueRankingItem]
    top_by_waiting_time: list[QueueRankingItem]
    database: str | None = None
    observed_at: str | None = None
    coverage: dict[str, Any] | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> ProjectQueueMetrics:
        return cls(
            project_id=str(raw.get("projectId", "")),
            range=str(raw.get("range", "")),
            database=_opt_str(raw.get("database")),
            observed_at=_opt_str(raw.get("observedAt")),
            totals=QueueMetricTotals.from_dict(raw.get("totals")),
            previous_totals=QueueMetricTotals.from_dict(raw.get("previousTotals")),
            series=[QueueMetricsSeriesPoint.from_dict(item) for item in raw.get("series", []) if isinstance(item, Mapping)],
            top_by_volume=[QueueRankingItem.from_dict(item) for item in raw.get("topByVolume", []) if isinstance(item, Mapping)],
            top_by_failures=[QueueRankingItem.from_dict(item) for item in raw.get("topByFailures", []) if isinstance(item, Mapping)],
            top_by_waiting_time=[QueueRankingItem.from_dict(item) for item in raw.get("topByWaitingTime", []) if isinstance(item, Mapping)],
            coverage=dict(raw["coverage"]) if isinstance(raw.get("coverage"), Mapping) else None,
        )


@dataclass(frozen=True, slots=True)
class QueueMetrics:
    project_id: str
    database: str
    queue: str
    range: str
    totals: QueueMetricTotals
    previous_totals: QueueMetricTotals
    series: list[QueueMetricsSeriesPoint]
    observed_at: str | None = None
    coverage: dict[str, Any] | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueMetrics:
        return cls(
            project_id=str(raw.get("projectId", "")),
            database=str(raw.get("database", "")),
            queue=str(raw.get("queue", "")),
            range=str(raw.get("range", "")),
            observed_at=_opt_str(raw.get("observedAt")),
            totals=QueueMetricTotals.from_dict(raw.get("totals")),
            previous_totals=QueueMetricTotals.from_dict(raw.get("previousTotals")),
            series=[QueueMetricsSeriesPoint.from_dict(item) for item in raw.get("series", []) if isinstance(item, Mapping)],
            coverage=dict(raw["coverage"]) if isinstance(raw.get("coverage"), Mapping) else None,
        )


@dataclass(frozen=True, slots=True)
class QueueErrorGroup:
    signature: str
    count: int
    first_seen_at: str
    last_seen_at: str
    example_message_id: str
    example_error: str | None = None

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueErrorGroup:
        return cls(
            signature=str(raw.get("signature", "")),
            count=int(raw.get("count", 0)),
            first_seen_at=str(raw.get("firstSeenAt", "")),
            last_seen_at=str(raw.get("lastSeenAt", "")),
            example_message_id=str(raw.get("exampleMessageId", "")),
            example_error=_opt_str(raw.get("exampleError")),
        )


@dataclass(frozen=True, slots=True)
class QueueErrorsResult:
    project_id: str
    database: str
    queue: str
    scanned: int
    truncated: bool
    groups: list[QueueErrorGroup]

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> QueueErrorsResult:
        return cls(
            project_id=str(raw.get("projectId", "")),
            database=str(raw.get("database", "")),
            queue=str(raw.get("queue", "")),
            scanned=int(raw.get("scanned", 0)),
            truncated=bool(raw.get("truncated", False)),
            groups=[QueueErrorGroup.from_dict(item) for item in raw.get("groups", []) if isinstance(item, Mapping)],
        )
