from __future__ import annotations

import re
from collections.abc import Mapping
from dataclasses import dataclass, replace
from typing import Any, Generic, TypeVar

import httpx

from .errors import TerraScaleError
from .models import DeletedResponse
from .paths import scoped_path, validate_segment
from .transport import AsyncTransport, RequestOptions, SyncTransport
from .transport_helpers import PreparedCall, normalize_headers, validate_base_url


def files_root(root: str, override: str | None) -> str:
    if override:
        return validate_base_url(override)
    url = httpx.URL(root)
    if url.host in ("terrascale.tech", "www.terrascale.tech"):
        return str(url.copy_with(host="files.terrascale.tech")).rstrip("/")
    return root


@dataclass(frozen=True, slots=True)
class TenantInfo:
    id: str
    project_id: str
    type: str
    external_id: str
    display_name: str
    attributes: Mapping[str, str]
    created_at: str
    database_count: int | None

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> TenantInfo:
        return cls(
            data["id"],
            data.get("projectId", ""),
            data.get("type", ""),
            data.get("externalId", ""),
            data.get("displayName", ""),
            data.get("attributes") or {},
            data.get("createdAt", ""),
            data.get("databaseCount"),
        )


@dataclass(frozen=True, slots=True)
class BucketInfo:
    id: str
    project_id: str
    name: str
    created_at: str

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> BucketInfo:
        return cls(data["id"], data["projectId"], data["name"], data["createdAt"])


@dataclass(frozen=True, slots=True)
class ObjectInfo:
    id: str
    bucket_id: str
    key: str
    content_type: str
    size_bytes: int
    sha256: str
    updated_at: str

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> ObjectInfo:
        return cls(
            data["id"],
            data["bucketId"],
            data["key"],
            data["contentType"],
            data["sizeBytes"],
            data["sha256"],
            data["updatedAt"],
        )


@dataclass(frozen=True, slots=True)
class DownloadedObject:
    key: str
    body: bytes
    status: int
    headers: httpx.Headers
    content_type: str
    content_length: int | None
    content_range: str | None
    etag: str | None
    last_modified: str | None
    sha256: str | None

    @property
    def partial(self) -> bool:
        return self.status == 206

    @property
    def not_modified(self) -> bool:
        return self.status == 304

    @classmethod
    def from_response(cls, key: str, response: httpx.Response) -> DownloadedObject:
        h = response.headers
        length = h.get("content-length", "")
        return cls(
            key,
            response.content,
            response.status_code,
            h,
            h.get("content-type", "application/octet-stream"),
            int(length) if length.isdecimal() else None,
            h.get("content-range"),
            h.get("etag"),
            h.get("last-modified"),
            h.get("x-terrascale-sha256"),
        )


T = TypeVar("T")
Transport = TypeVar("Transport", SyncTransport, AsyncTransport)


@dataclass(frozen=True, slots=True)
class FilesPage(Generic[T]):
    items: list[T]
    next_cursor: str | None


def _segment(value: str) -> str:
    if not isinstance(value, str) or not value.strip() or "/" in value:
        raise TerraScaleError("invalid", "validation_error", "Expected a nonblank path segment without slashes.")
    return validate_segment(value)


@dataclass(frozen=True, slots=True)
class _Files(Generic[Transport]):
    _transport: Transport
    _root: str
    project_id: str | None
    tenant_id: str | None = None

    def __post_init__(self) -> None:
        if self.project_id is not None:
            _segment(self.project_id)
        if self.tenant_id is not None:
            _tenant_id(self.tenant_id)

    def _path(self, bucket: str | None = None) -> str:
        scope = ("tenants", self.tenant_id) if self.tenant_id is not None else ()
        path = scoped_path(self.project_id, *scope, "buckets")
        return path if bucket is None else f"{path}/{_segment(bucket)}"

    def _object(self, bucket: str, key: str) -> str:
        parts = key.lstrip("/").split("/")
        return self._path(bucket) + "/objects/" + "/".join(_segment(part) for part in parts)

    def _prepare(self, method: str, path: str, options: RequestOptions | None, **kwargs: Any) -> PreparedCall:
        call = self._transport.state.prepare(method, path, options=options, **kwargs)
        call.files_root = self._root
        call.bypass_cache = True
        return call

    def _transfer(
        self,
        bucket: str,
        key: str,
        options: RequestOptions | None,
        if_match: str | None,
        if_none_match: str | None,
        *,
        body: bytes | None = None,
        content_type: str | None = None,
        byte_range: str | None = None,
        disposition: str | None = None,
    ) -> PreparedCall:
        headers = dict(options.headers or {}) if options else {}
        if if_match is not None:
            headers["if-match"] = if_match
        if if_none_match is not None:
            headers["if-none-match"] = if_none_match
        if byte_range is not None:
            headers["range"] = "bytes=" + byte_range.removeprefix("bytes=")
        opts = replace(options or RequestOptions(), headers=headers)
        path = self._object(bucket, key)
        if body is None:
            call = self._prepare("GET", path, opts, query={"disposition": disposition})
            call.download = True
            return call
        call = self._prepare("PUT", path, opts, body_bytes=body, idempotent=True)
        if "if-match" in call.headers or "if-none-match" in call.headers:
            call.idempotent = False
        call.headers.update(normalize_headers({"content-type": content_type or "application/octet-stream"}))
        return call


def _tenant_id(value: str) -> str:
    if not isinstance(value, str) or not re.fullmatch("[0-9a-f]{32}", value):
        raise TerraScaleError("invalid", "validation_error", "tenant_id must be 32 lowercase hexadecimal characters.")
    return value


def _query(limit: int | None, cursor: str | None, prefix: str | None = None) -> dict[str, str | None]:
    return {"limit": str(limit) if limit is not None else None, "cursor": cursor or None, "prefix": prefix or None}


@dataclass(frozen=True, slots=True)
class FilesClient(_Files[SyncTransport]):
    def for_tenant(self, tenant_id: str) -> FilesClient:
        return replace(self, tenant_id=_tenant_id(tenant_id))

    def _send(self, call: PreparedCall) -> Any:
        data, _ = self._transport._send_prepared(call)
        return data

    def create_bucket(self, name: str, *, options: RequestOptions | None = None) -> BucketInfo:
        _segment(name)
        call = self._prepare("POST", self._path(), options, json_body={"name": name})
        return BucketInfo.from_dict(self._send(call))

    def delete_bucket(self, name: str, *, options: RequestOptions | None = None) -> DeletedResponse:
        call = self._prepare("DELETE", self._path(name), options, idempotent=True)
        return DeletedResponse.from_dict(self._send(call))

    def delete_object(self, bucket: str, key: str, *, options: RequestOptions | None = None) -> DeletedResponse:
        call = self._prepare("DELETE", self._object(bucket, key), options, idempotent=True)
        return DeletedResponse.from_dict(self._send(call))

    def put_object(
        self,
        bucket: str,
        key: str,
        body: bytes,
        *,
        content_type: str | None = None,
        if_match: str | None = None,
        if_none_match: str | None = None,
        options: RequestOptions | None = None,
    ) -> ObjectInfo:
        if not isinstance(body, bytes):
            raise TerraScaleError("invalid", "validation_error", "body must be bytes.")
        call = self._transfer(bucket, key, options, if_match, if_none_match, body=body, content_type=content_type)
        return ObjectInfo.from_dict(self._send(call))

    def get_object(
        self,
        bucket: str,
        key: str,
        *,
        if_match: str | None = None,
        if_none_match: str | None = None,
        byte_range: str | None = None,
        disposition: str | None = None,
        options: RequestOptions | None = None,
    ) -> DownloadedObject:
        call = self._transfer(
            bucket, key, options, if_match, if_none_match, byte_range=byte_range, disposition=disposition
        )
        return DownloadedObject.from_response(key, self._send(call))

    def list_buckets_page(
        self, *, limit: int | None = None, cursor: str | None = None, options: RequestOptions | None = None
    ) -> FilesPage[BucketInfo]:
        call = self._prepare("GET", self._path(), options, query=_query(limit, cursor))
        data = self._send(call)
        return FilesPage([BucketInfo.from_dict(item) for item in data["items"]], data.get("nextCursor") or None)

    def list_buckets(
        self, *, limit: int | None = None, cursor: str | None = None, options: RequestOptions | None = None
    ) -> list[BucketInfo]:
        page = self.list_buckets_page(limit=limit, cursor=cursor, options=options)
        return page.items

    def list_objects_page(
        self,
        bucket: str,
        *,
        prefix: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> FilesPage[ObjectInfo]:
        call = self._prepare("GET", self._path(bucket) + "/objects", options, query=_query(limit, cursor, prefix))
        data = self._send(call)
        return FilesPage([ObjectInfo.from_dict(item) for item in data["items"]], data.get("nextCursor") or None)

    def list_objects(
        self,
        bucket: str,
        *,
        prefix: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> list[ObjectInfo]:
        page = self.list_objects_page(bucket, prefix=prefix, limit=limit, cursor=cursor, options=options)
        return page.items


@dataclass(frozen=True, slots=True)
class AsyncFilesClient(_Files[AsyncTransport]):
    def for_tenant(self, tenant_id: str) -> AsyncFilesClient:
        return replace(self, tenant_id=_tenant_id(tenant_id))

    async def _send(self, call: PreparedCall) -> Any:
        data, _ = await self._transport._send_prepared(call)
        return data

    async def create_bucket(self, name: str, *, options: RequestOptions | None = None) -> BucketInfo:
        _segment(name)
        call = self._prepare("POST", self._path(), options, json_body={"name": name})
        return BucketInfo.from_dict(await self._send(call))

    async def delete_bucket(self, name: str, *, options: RequestOptions | None = None) -> DeletedResponse:
        call = self._prepare("DELETE", self._path(name), options, idempotent=True)
        return DeletedResponse.from_dict(await self._send(call))

    async def delete_object(self, bucket: str, key: str, *, options: RequestOptions | None = None) -> DeletedResponse:
        call = self._prepare("DELETE", self._object(bucket, key), options, idempotent=True)
        return DeletedResponse.from_dict(await self._send(call))

    async def put_object(
        self,
        bucket: str,
        key: str,
        body: bytes,
        *,
        content_type: str | None = None,
        if_match: str | None = None,
        if_none_match: str | None = None,
        options: RequestOptions | None = None,
    ) -> ObjectInfo:
        if not isinstance(body, bytes):
            raise TerraScaleError("invalid", "validation_error", "body must be bytes.")
        call = self._transfer(bucket, key, options, if_match, if_none_match, body=body, content_type=content_type)
        return ObjectInfo.from_dict(await self._send(call))

    async def get_object(
        self,
        bucket: str,
        key: str,
        *,
        if_match: str | None = None,
        if_none_match: str | None = None,
        byte_range: str | None = None,
        disposition: str | None = None,
        options: RequestOptions | None = None,
    ) -> DownloadedObject:
        call = self._transfer(
            bucket, key, options, if_match, if_none_match, byte_range=byte_range, disposition=disposition
        )
        return DownloadedObject.from_response(key, await self._send(call))

    async def list_buckets_page(
        self, *, limit: int | None = None, cursor: str | None = None, options: RequestOptions | None = None
    ) -> FilesPage[BucketInfo]:
        call = self._prepare("GET", self._path(), options, query=_query(limit, cursor))
        data = await self._send(call)
        return FilesPage([BucketInfo.from_dict(item) for item in data["items"]], data.get("nextCursor") or None)

    async def list_buckets(
        self, *, limit: int | None = None, cursor: str | None = None, options: RequestOptions | None = None
    ) -> list[BucketInfo]:
        page = await self.list_buckets_page(limit=limit, cursor=cursor, options=options)
        return page.items

    async def list_objects_page(
        self,
        bucket: str,
        *,
        prefix: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> FilesPage[ObjectInfo]:
        call = self._prepare("GET", self._path(bucket) + "/objects", options, query=_query(limit, cursor, prefix))
        data = await self._send(call)
        return FilesPage([ObjectInfo.from_dict(item) for item in data["items"]], data.get("nextCursor") or None)

    async def list_objects(
        self,
        bucket: str,
        *,
        prefix: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> list[ObjectInfo]:
        page = await self.list_objects_page(bucket, prefix=prefix, limit=limit, cursor=cursor, options=options)
        return page.items
