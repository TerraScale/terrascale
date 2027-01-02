from __future__ import annotations

from collections.abc import Mapping, Sequence
from typing import TYPE_CHECKING, Any

import httpx

if TYPE_CHECKING:
    from typing_extensions import Self

from .database import AsyncDatabaseClient, DatabaseClient
from .errors import TerraScaleError
from .files import AsyncFilesClient, FilesClient, TenantInfo, files_root
from .models import (
    DatabaseDetails,
    DatabaseInfo,
    DatabasePage,
    DeletedResponse,
    HealthResponse,
    ReadCacheInfo,
)
from .paths import scoped_path
from .queue_batcher import set_sync_auto_batch
from .queue_batcher_async import set_async_auto_batch
from .queue_metrics_models import ProjectQueueMetrics, ProjectQueuesPage
from .queue_models import MAX_QUEUE_LIST_LIMIT, PROJECT_QUEUE_SORTS, QUEUE_METRICS_RANGES, check_int_range
from .transport import (
    DEFAULT_MAX_ATTEMPTS,
    DEFAULT_TIMEOUT_SECONDS,
    AsyncTransport,
    RequestOptions,
    SyncTransport,
    TransportConfig,
)


def _unwrap_database_page(raw: Any) -> DatabasePage:
    if isinstance(raw, dict) and isinstance(raw.get("items"), list):
        return DatabasePage.from_dict(raw)
    raise TerraScaleError("parse", "parse_error", 'Expected a JSON object with an "items" array.')


def _page_query(limit: int | None, cursor: str | None) -> dict[str, str | None] | None:
    if limit is None and not cursor:
        return None
    return {
        "limit": str(limit) if limit is not None else None,
        "cursor": cursor if cursor else None,
    }


class TerraScaleClient:
    def __init__(
        self,
        base_url: str,
        *,
        files_base_url: str | None = None,
        api_key: str | None = None,
        token: str | None = None,
        project_id: str | None = None,
        timeout: float | None = DEFAULT_TIMEOUT_SECONDS,
        max_attempts: int = DEFAULT_MAX_ATTEMPTS,
        forward_bookmarks: bool = True,
        etag_cache_size: int = 256,
        headers: Mapping[str, str] | None = None,
        region_urls: Mapping[str, str] | None = None,
        queue_auto_batch: bool = True,
        http_client: httpx.Client | None = None,
    ) -> None:
        config = TransportConfig(
            base_url=base_url,
            api_key=api_key,
            token=token,
            timeout=timeout,
            max_attempts=max_attempts,
            forward_bookmarks=forward_bookmarks,
            etag_cache_size=etag_cache_size,
            headers=headers,
            region_urls=region_urls,
        )
        self._transport = SyncTransport(config, http_client=http_client)
        if not queue_auto_batch:
            set_sync_auto_batch(self._transport, False)
        self.project_id = project_id or None
        self.files_base_url = files_root(self.base_url, files_base_url)

    def __enter__(self) -> Self:
        return self

    def __exit__(self, *_args: object) -> None:
        self.close()

    def close(self) -> None:
        self._transport.close()

    @property
    def base_url(self) -> str:
        return self._transport.state.root

    @property
    def bookmark(self) -> str | None:
        return self._transport.state.bookmark

    @property
    def last_read_cache_info(self) -> ReadCacheInfo | None:
        return self._transport.state.last_read_cache_info

    def set_bookmark(self, bookmark: str | None) -> None:
        self._transport.state.set_bookmark(bookmark)

    def set_token(self, token: str | None) -> None:
        self._transport.state.set_token(token)

    def clear_read_cache(self) -> None:
        self._transport.state.clear_read_cache()

    def health(self, options: RequestOptions | None = None) -> HealthResponse:
        raw = self._transport.json("GET", "/health", options=options)
        return HealthResponse.from_dict(raw)

    def ready(self, options: RequestOptions | None = None) -> HealthResponse:
        raw = self._transport.json("GET", "/ready", options=options)
        return HealthResponse.from_dict(raw)

    def list_databases_page(
        self,
        *,
        project_id: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> DatabasePage:
        pid = project_id if project_id is not None else self.project_id
        raw = self._transport.json("GET", scoped_path(pid, "databases"), query=_page_query(limit, cursor), options=options)
        return _unwrap_database_page(raw)

    def list_databases(
        self,
        *,
        project_id: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> list[DatabaseInfo]:
        return self.list_databases_page(
            project_id=project_id,
            limit=limit,
            cursor=cursor,
            options=options,
        ).items

    def create_database(
        self,
        name: str,
        *,
        project_id: str | None = None,
        regions: Sequence[str] | None = None,
        options: RequestOptions | None = None,
    ) -> DatabaseInfo:
        pid = project_id if project_id is not None else self.project_id
        body: dict[str, Any] = {"name": name}
        if regions:
            body["regions"] = list(regions)
        raw = self._transport.json("POST", scoped_path(pid, "databases"), json_body=body, options=options)
        return DatabaseInfo.from_dict(raw)

    def get_database(
        self,
        name: str,
        *,
        project_id: str | None = None,
        options: RequestOptions | None = None,
    ) -> DatabaseDetails:
        pid = project_id if project_id is not None else self.project_id
        raw = self._transport.json("GET", scoped_path(pid, "databases", name), options=options)
        return DatabaseDetails.from_dict(raw)

    def delete_database(
        self,
        name: str,
        *,
        project_id: str | None = None,
        options: RequestOptions | None = None,
    ) -> DeletedResponse:
        pid = project_id if project_id is not None else self.project_id
        raw = self._transport.json("DELETE", scoped_path(pid, "databases", name), idempotent=True, options=options)
        return DeletedResponse.from_dict(raw)

    def files(self, project_id: str | None = None) -> FilesClient:
        return FilesClient(self._transport, self.files_base_url, self.project_id if project_id is None else project_id)

    def ensure_tenant(
        self, type: str, external_id: str, display_name: str, *, attributes: Mapping[str, str] | None = None,
        project_id: str | None = None, options: RequestOptions | None = None,
    ) -> TenantInfo:
        body: dict[str, Any] = {"type": type, "externalId": external_id, "displayName": display_name}
        if attributes is not None:
            body["attributes"] = dict(attributes)
        path = scoped_path(self.project_id if project_id is None else project_id, "tenants")
        raw = self._transport.json("POST", path, json_body=body, idempotent=True, options=options)
        return TenantInfo.from_dict(raw)

    def db(self, name: str, *, project_id: str | None = None) -> DatabaseClient:
        pid = project_id if project_id is not None else self.project_id
        return DatabaseClient(self._transport, pid, name)

    def list_project_queues(
        self,
        *,
        project_id: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        database: str | None = None,
        search: str | None = None,
        sort: str | None = None,
        options: RequestOptions | None = None,
    ) -> ProjectQueuesPage:
        check_int_range("limit", limit, 1, MAX_QUEUE_LIST_LIMIT)
        if sort is not None and sort not in PROJECT_QUEUE_SORTS:
            raise TerraScaleError("invalid", "validation_error", "sort must be one of problems, depth, throughput, failures or name.")
        pid = project_id if project_id is not None else self.project_id
        query: dict[str, str | None] = {}
        if limit is not None:
            query["limit"] = str(limit)
        if cursor:
            query["cursor"] = cursor
        if database:
            query["database"] = database
        if search:
            query["search"] = search
        if sort is not None:
            query["sort"] = sort
        raw = self._transport.json("GET", scoped_path(pid, "queues"), query=query or None, options=options)
        return ProjectQueuesPage.from_dict(raw)

    def project_queue_metrics(
        self,
        *,
        project_id: str | None = None,
        range: str | None = None,
        database: str | None = None,
        options: RequestOptions | None = None,
    ) -> ProjectQueueMetrics:
        if range is not None and range not in QUEUE_METRICS_RANGES:
            raise TerraScaleError("invalid", "validation_error", "range must be one of 1h, 24h, 7d or 30d.")
        pid = project_id if project_id is not None else self.project_id
        query: dict[str, str | None] = {}
        if range is not None:
            query["range"] = range
        if database:
            query["database"] = database
        raw = self._transport.json("GET", scoped_path(pid, "queue-metrics"), query=query or None, options=options)
        return ProjectQueueMetrics.from_dict(raw)

    def call_function(
        self,
        function: str,
        handler: str,
        args: Any = None,
        *,
        project_id: str | None = None,
        environment: str | None = None,
        idempotency_key: str | None = None,
        options: RequestOptions | None = None,
    ) -> Any:
        pid = project_id if project_id is not None else self.project_id
        query = {"environment": environment} if environment else None
        headers = dict(options.headers) if options and options.headers else {}
        if idempotency_key:
            headers["Idempotency-Key"] = idempotency_key
        req_opts = options if (not headers and not options) else RequestOptions(
            timeout=options.timeout if options else None,
            max_attempts=options.max_attempts if options else None,
            headers=headers or None,
            bypass_cache=options.bypass_cache if options else False,
        )
        return self._transport.json(
            "POST",
            scoped_path(pid, "functions", function, "handlers", handler, "call"),
            query=query,
            json_body=args,
            options=req_opts,
        )


class AsyncTerraScaleClient:
    def __init__(
        self,
        base_url: str,
        *,
        files_base_url: str | None = None,
        api_key: str | None = None,
        token: str | None = None,
        project_id: str | None = None,
        timeout: float | None = DEFAULT_TIMEOUT_SECONDS,
        max_attempts: int = DEFAULT_MAX_ATTEMPTS,
        forward_bookmarks: bool = True,
        etag_cache_size: int = 256,
        headers: Mapping[str, str] | None = None,
        region_urls: Mapping[str, str] | None = None,
        queue_auto_batch: bool = True,
        http_client: httpx.AsyncClient | None = None,
    ) -> None:
        config = TransportConfig(
            base_url=base_url,
            api_key=api_key,
            token=token,
            timeout=timeout,
            max_attempts=max_attempts,
            forward_bookmarks=forward_bookmarks,
            etag_cache_size=etag_cache_size,
            headers=headers,
            region_urls=region_urls,
        )
        self._transport = AsyncTransport(config, http_client=http_client)
        if not queue_auto_batch:
            set_async_auto_batch(self._transport, False)
        self.project_id = project_id or None
        self.files_base_url = files_root(self.base_url, files_base_url)

    async def __aenter__(self) -> Self:
        return self

    async def __aexit__(self, *_args: object) -> None:
        await self.aclose()

    async def aclose(self) -> None:
        await self._transport.aclose()

    @property
    def base_url(self) -> str:
        return self._transport.state.root

    @property
    def bookmark(self) -> str | None:
        return self._transport.state.bookmark

    @property
    def last_read_cache_info(self) -> ReadCacheInfo | None:
        return self._transport.state.last_read_cache_info

    def set_bookmark(self, bookmark: str | None) -> None:
        self._transport.state.set_bookmark(bookmark)

    def set_token(self, token: str | None) -> None:
        self._transport.state.set_token(token)

    def clear_read_cache(self) -> None:
        self._transport.state.clear_read_cache()

    async def health(self, options: RequestOptions | None = None) -> HealthResponse:
        raw = await self._transport.json("GET", "/health", options=options)
        return HealthResponse.from_dict(raw)

    async def ready(self, options: RequestOptions | None = None) -> HealthResponse:
        raw = await self._transport.json("GET", "/ready", options=options)
        return HealthResponse.from_dict(raw)

    async def list_databases_page(
        self,
        *,
        project_id: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> DatabasePage:
        pid = project_id if project_id is not None else self.project_id
        raw = await self._transport.json("GET", scoped_path(pid, "databases"), query=_page_query(limit, cursor), options=options)
        return _unwrap_database_page(raw)

    async def list_databases(
        self,
        *,
        project_id: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        options: RequestOptions | None = None,
    ) -> list[DatabaseInfo]:
        page = await self.list_databases_page(
            project_id=project_id,
            limit=limit,
            cursor=cursor,
            options=options,
        )
        return page.items

    async def create_database(
        self,
        name: str,
        *,
        project_id: str | None = None,
        regions: Sequence[str] | None = None,
        options: RequestOptions | None = None,
    ) -> DatabaseInfo:
        pid = project_id if project_id is not None else self.project_id
        body: dict[str, Any] = {"name": name}
        if regions:
            body["regions"] = list(regions)
        raw = await self._transport.json("POST", scoped_path(pid, "databases"), json_body=body, options=options)
        return DatabaseInfo.from_dict(raw)

    async def get_database(
        self,
        name: str,
        *,
        project_id: str | None = None,
        options: RequestOptions | None = None,
    ) -> DatabaseDetails:
        pid = project_id if project_id is not None else self.project_id
        raw = await self._transport.json("GET", scoped_path(pid, "databases", name), options=options)
        return DatabaseDetails.from_dict(raw)

    async def delete_database(
        self,
        name: str,
        *,
        project_id: str | None = None,
        options: RequestOptions | None = None,
    ) -> DeletedResponse:
        pid = project_id if project_id is not None else self.project_id
        raw = await self._transport.json("DELETE", scoped_path(pid, "databases", name), idempotent=True, options=options)
        return DeletedResponse.from_dict(raw)

    def files(self, project_id: str | None = None) -> AsyncFilesClient:
        return AsyncFilesClient(self._transport, self.files_base_url, self.project_id if project_id is None else project_id)

    async def ensure_tenant(
        self, type: str, external_id: str, display_name: str, *, attributes: Mapping[str, str] | None = None,
        project_id: str | None = None, options: RequestOptions | None = None,
    ) -> TenantInfo:
        body: dict[str, Any] = {"type": type, "externalId": external_id, "displayName": display_name}
        if attributes is not None:
            body["attributes"] = dict(attributes)
        path = scoped_path(self.project_id if project_id is None else project_id, "tenants")
        raw = await self._transport.json("POST", path, json_body=body, idempotent=True, options=options)
        return TenantInfo.from_dict(raw)

    def db(self, name: str, *, project_id: str | None = None) -> AsyncDatabaseClient:
        pid = project_id if project_id is not None else self.project_id
        return AsyncDatabaseClient(self._transport, pid, name)

    async def list_project_queues(
        self,
        *,
        project_id: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
        database: str | None = None,
        search: str | None = None,
        sort: str | None = None,
        options: RequestOptions | None = None,
    ) -> ProjectQueuesPage:
        check_int_range("limit", limit, 1, MAX_QUEUE_LIST_LIMIT)
        if sort is not None and sort not in PROJECT_QUEUE_SORTS:
            raise TerraScaleError("invalid", "validation_error", "sort must be one of problems, depth, throughput, failures or name.")
        pid = project_id if project_id is not None else self.project_id
        query: dict[str, str | None] = {}
        if limit is not None:
            query["limit"] = str(limit)
        if cursor:
            query["cursor"] = cursor
        if database:
            query["database"] = database
        if search:
            query["search"] = search
        if sort is not None:
            query["sort"] = sort
        raw = await self._transport.json("GET", scoped_path(pid, "queues"), query=query or None, options=options)
        return ProjectQueuesPage.from_dict(raw)

    async def project_queue_metrics(
        self,
        *,
        project_id: str | None = None,
        range: str | None = None,
        database: str | None = None,
        options: RequestOptions | None = None,
    ) -> ProjectQueueMetrics:
        if range is not None and range not in QUEUE_METRICS_RANGES:
            raise TerraScaleError("invalid", "validation_error", "range must be one of 1h, 24h, 7d or 30d.")
        pid = project_id if project_id is not None else self.project_id
        query: dict[str, str | None] = {}
        if range is not None:
            query["range"] = range
        if database:
            query["database"] = database
        raw = await self._transport.json("GET", scoped_path(pid, "queue-metrics"), query=query or None, options=options)
        return ProjectQueueMetrics.from_dict(raw)

    async def call_function(
        self,
        function: str,
        handler: str,
        args: Any = None,
        *,
        project_id: str | None = None,
        environment: str | None = None,
        idempotency_key: str | None = None,
        options: RequestOptions | None = None,
    ) -> Any:
        pid = project_id if project_id is not None else self.project_id
        query = {"environment": environment} if environment else None
        headers = dict(options.headers) if options and options.headers else {}
        if idempotency_key:
            headers["Idempotency-Key"] = idempotency_key
        req_opts = options if (not headers and not options) else RequestOptions(
            timeout=options.timeout if options else None,
            max_attempts=options.max_attempts if options else None,
            headers=headers or None,
            bypass_cache=options.bypass_cache if options else False,
        )
        return await self._transport.json(
            "POST",
            scoped_path(pid, "functions", function, "handlers", handler, "call"),
            query=query,
            json_body=args,
            options=req_opts,
        )
