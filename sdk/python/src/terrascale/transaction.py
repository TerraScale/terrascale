from __future__ import annotations

from collections.abc import Awaitable, Callable, Mapping, Sequence
from typing import Any

from .collection import (
    AsyncCollectionHandle,
    CollectionHandle,
    merge_unset_patch,
    validate_document_payload,
)
from .filter import TRANSACTION_OP_TO_WIRE
from .models import TransactionResponse
from .transport import RequestOptions


def _collection_name(target: str | CollectionHandle | AsyncCollectionHandle) -> str:
    return target if isinstance(target, str) else target.name


class _BaseTransactionBuilder:
    def __init__(self) -> None:
        self._operations: list[dict[str, Any]] = []

    @property
    def size(self) -> int:
        return len(self._operations)

    @property
    def operations(self) -> list[dict[str, Any]]:
        return list(self._operations)

    def create(
        self,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        data: Mapping[str, Any],
        *,
        document_id: str | None = None,
    ) -> Any:
        payload = validate_document_payload(data, "Transaction document")
        return self._push("create", collection, document_id, payload)

    def update(
        self,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        document_id: str,
        data: Mapping[str, Any],
        *,
        unset: Sequence[str] | None = None,
    ) -> Any:
        payload = merge_unset_patch(data, unset)
        return self._push("update", collection, document_id, payload)

    def upsert(
        self,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        document_id: str,
        data: Mapping[str, Any],
    ) -> Any:
        payload = validate_document_payload(data, "Transaction document")
        return self._push("upsert", collection, document_id, payload)

    def delete(
        self,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        document_id: str,
    ) -> Any:
        return self._push("delete", collection, document_id, None)

    def to_request(self) -> dict[str, Any]:
        return {"operations": list(self._operations)}

    def _push(
        self,
        op: str,
        collection: str | CollectionHandle | AsyncCollectionHandle,
        document_id: str | None,
        data: dict[str, Any] | None,
    ) -> Any:
        entry: dict[str, Any] = {
            "op": TRANSACTION_OP_TO_WIRE[op],
            "collection": _collection_name(collection),
        }
        if document_id is not None:
            entry["id"] = document_id
        if data is not None:
            entry["data"] = data
        self._operations.append(entry)
        return self


class TransactionBuilder(_BaseTransactionBuilder):
    def __init__(self, executor: Callable[[dict[str, Any], RequestOptions | None], TransactionResponse]) -> None:
        super().__init__()
        self._executor = executor

    def commit(self, options: RequestOptions | None = None) -> TransactionResponse:
        return self._executor(self.to_request(), options)


class AsyncTransactionBuilder(_BaseTransactionBuilder):
    def __init__(self, executor: Callable[[dict[str, Any], RequestOptions | None], Awaitable[TransactionResponse]]) -> None:
        super().__init__()
        self._executor = executor

    async def commit(self, options: RequestOptions | None = None) -> TransactionResponse:
        return await self._executor(self.to_request(), options)
