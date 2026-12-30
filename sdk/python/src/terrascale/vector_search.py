from __future__ import annotations

import math
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from typing import Any

from .errors import TerraScaleError
from .filter import resolve_filter

VECTOR_SEARCH_MAX_LIMIT = 1000


def _invalid(message: str) -> TerraScaleError:
    return TerraScaleError("invalid", "validation_error", message)


def _vector_field_and_values(field: Any, vector: Any) -> tuple[str, list[float]]:
    if not isinstance(field, str) or not field.strip():
        raise _invalid("field must be a non-empty field name.")
    if isinstance(vector, (str, bytes)) or not isinstance(vector, Sequence) or len(vector) == 0:
        raise _invalid("vector must be a non-empty array of numbers.")
    values: list[float] = []
    for value in vector:
        if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
            raise _invalid("vector must contain only finite numbers.")
        values.append(float(value))
    return field, values


def build_search_vector(vector: Mapping[str, Any]) -> dict[str, Any]:
    if not isinstance(vector, Mapping):
        raise _invalid('vector must be a mapping with "field" and "vector".')
    field, values = _vector_field_and_values(vector.get("field"), vector.get("vector"))
    return {"field": field, "vector": values}


def build_vector_search_request(
    field: str,
    vector: Sequence[float],
    *,
    where: Mapping[str, Any] | None,
    limit: int | None,
) -> dict[str, Any]:
    field, values = _vector_field_and_values(field, vector)
    if limit is not None and (isinstance(limit, bool) or not isinstance(limit, int) or limit < 1 or limit > VECTOR_SEARCH_MAX_LIMIT):
        raise _invalid(f"limit must be an integer between 1 and {VECTOR_SEARCH_MAX_LIMIT}.")
    req: dict[str, Any] = {"field": field, "vector": values}
    if where is not None:
        req["where"] = resolve_filter(where)
    if limit is not None:
        req["limit"] = limit
    return req


@dataclass(frozen=True, slots=True)
class VectorSearchHit:
    id: str
    score: float

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> VectorSearchHit:
        return cls(id=str(raw.get("id", "")), score=float(raw.get("score", 0.0)))

    def to_dict(self) -> dict[str, Any]:
        return {"id": self.id, "score": self.score}


@dataclass(frozen=True, slots=True)
class VectorSearchResponse:
    items: list[VectorSearchHit]

    @classmethod
    def from_dict(cls, raw: Mapping[str, Any]) -> VectorSearchResponse:
        raw_items = raw.get("items")
        items = [VectorSearchHit.from_dict(item) for item in raw_items if isinstance(item, Mapping)] if isinstance(raw_items, list) else []
        return cls(items=items)

    def to_dict(self) -> dict[str, Any]:
        return {"items": [item.to_dict() for item in self.items]}
