from __future__ import annotations

import asyncio
from collections.abc import AsyncIterator, Mapping, Sequence
from contextlib import asynccontextmanager
from typing import Any

from mcp.server.mcpserver import MCPServer
from mcp.types import CallToolResult, ToolAnnotations
from terrascale import AsyncTerraScaleClient, RequestOptions, TerraScaleError
from terrascale.canonical import to_include_spec, to_sort_specs
from terrascale.filter import resolve_filter

from .config import TerraScaleMcpConfig
from .safety import (
    MAX_AGGREGATE_GROUP_BY,
    MAX_INCLUDE_RELATIONS,
    MAX_SELECT_FIELDS,
    tool_error,
    tool_ok,
    tool_write_ok,
    validate_bulk_documents,
    validate_collection,
    validate_document_id,
    validate_document_object,
    validate_limit,
    validate_metrics,
    validate_offset,
    validate_search_query,
    validate_sort,
    validate_string_list,
    validate_vector,
    validate_vector_field,
    validate_where,
)
from .tenancy import register_tenancy_tools

_READ_ONLY_ANNOTATIONS = ToolAnnotations(
    read_only_hint=True,
    destructive_hint=False,
    idempotent_hint=True,
    open_world_hint=False,
)

_WRITE_ANNOTATIONS = ToolAnnotations(
    read_only_hint=False,
    destructive_hint=False,
    idempotent_hint=False,
    open_world_hint=False,
)

_UPSERT_ANNOTATIONS = ToolAnnotations(
    read_only_hint=False,
    destructive_hint=False,
    idempotent_hint=True,
    open_world_hint=False,
)

_DELETE_ANNOTATIONS = ToolAnnotations(
    read_only_hint=False,
    destructive_hint=True,
    idempotent_hint=True,
    open_world_hint=False,
)


class _RuntimeState:
    def __init__(self, config: TerraScaleMcpConfig) -> None:
        self.config = config
        self.client: AsyncTerraScaleClient | None = None
        self.resolved_project_id: str | None = config.project_id
        self.collection_relations: dict[str, dict[str, str]] = {}

    def require_client(self) -> AsyncTerraScaleClient:
        if self.client is None:
            raise RuntimeError("TerraScale client is not initialized.")
        return self.client

    async def resolve_project_id(self) -> str:
        if self.resolved_project_id:
            return self.resolved_project_id
        if self.config.database is not None:
            details = await self.require_client().db(self.config.database).get()
            if details.project_id:
                self.resolved_project_id = details.project_id
                return details.project_id
        raise ValueError(
            "TERRASCALE_PROJECT_ID (or --project-id) is required for project tenancy tools "
            "when the project ID cannot be inferred from the configured database."
        )

    async def resolve_relation_target(self, database_name: str, collection: str, relation_name: str) -> str:
        cached = self.collection_relations.get(collection)
        if cached is not None and relation_name in cached:
            return cached[relation_name]
        definition = await self.require_client().db(database_name).collection(collection).describe()
        relations = {rel.name: rel.target_collection for rel in definition.relations}
        self.collection_relations[collection] = relations
        target = relations.get(relation_name)
        if not target:
            raise ValueError(
                f"Relation {relation_name!r} on collection {collection!r} is not permitted under allowed_collections."
            )
        return target


async def _validate_relation_path(
    state: _RuntimeState,
    database_name: str,
    collection: str,
    relation_path: str,
    allowed: frozenset[str],
) -> str:
    segments = relation_path.split(".")
    if any(not seg.strip() for seg in segments):
        raise ValueError(f"Relation path {relation_path!r} is invalid.")
    current = collection
    for segment in segments:
        target = await state.resolve_relation_target(database_name, current, segment.strip())
        if target not in allowed:
            raise ValueError(
                f"Relation {segment.strip()!r} targets collection {target!r}, which is not in the configured allowed collections."
            )
        current = target
    return current


async def _validate_where_relations(
    state: _RuntimeState,
    database_name: str,
    collection: str,
    node: Mapping[str, Any],
    allowed: frozenset[str],
) -> None:
    resolved = resolve_filter(node)
    if not isinstance(resolved, Mapping):
        return
    lower_map = {str(k).lower(): v for k, v in resolved.items()}
    op = lower_map.get("op")
    if isinstance(op, str) and op.lower() == "relation":
        rel_name = lower_map.get("relationname")
        if not isinstance(rel_name, str) or not rel_name.strip():
            raise ValueError("Relation filter is missing a valid relation name under allowed_collections.")
        target_col = await _validate_relation_path(state, database_name, collection, rel_name.strip(), allowed)
        rel_filter = lower_map.get("relationfilter")
        if isinstance(rel_filter, Mapping):
            await _validate_where_relations(state, database_name, target_col, rel_filter, allowed)
        return
    children = lower_map.get("children")
    if isinstance(children, list):
        for child in children:
            if isinstance(child, Mapping):
                await _validate_where_relations(state, database_name, collection, child, allowed)
    for key, val in resolved.items():
        if str(key).lower() == "$relation":
            raise ValueError("Invalid $relation filter is not permitted under allowed_collections.")
        if isinstance(val, Mapping) and any(str(sub_key).lower() == "$relation" for sub_key in val):
            raise ValueError("Invalid $relation filter is not permitted under allowed_collections.")


async def _enforce_allowed_relations(
    state: _RuntimeState,
    config: TerraScaleMcpConfig,
    database_name: str,
    collection: str,
    *,
    include: Sequence[str] | None = None,
    where: Mapping[str, Any] | None = None,
) -> None:
    allowed = config.allowed_collections
    if allowed is None:
        return
    if include:
        for rel in include:
            await _validate_relation_path(state, database_name, collection, rel, allowed)
    if where is not None:
        await _validate_where_relations(state, database_name, collection, where, allowed)


def _document_receipt(collection: str, doc: Any) -> dict[str, Any]:
    return {
        "collection": collection,
        "document": {
            "id": doc.id,
            "createdAt": doc.created_at,
            "updatedAt": doc.updated_at,
        },
        "truncated": True,
    }


def _cache_summary(info: Any) -> dict[str, Any]:
    return {
        "etag": info.etag,
        "cacheControl": info.cache_control,
        "notModified": info.not_modified,
        "fromCache": info.from_cache,
        "usedReadToken": info.used_read_token,
    }


def _read_options(bypass_cache: bool) -> RequestOptions | None:
    return RequestOptions(bypass_cache=True) if bypass_cache else None


def create_server(config: TerraScaleMcpConfig) -> MCPServer:
    state = _RuntimeState(config)

    @asynccontextmanager
    async def _lifespan(_server: MCPServer) -> AsyncIterator[None]:
        client = AsyncTerraScaleClient(
            config.base_url,
            api_key=config.api_key,
            token=config.token,
            project_id=config.project_id,
            timeout=config.timeout,
            forward_bookmarks=config.forward_bookmarks,
            etag_cache_size=config.etag_cache_size,
        )
        state.client = client
        try:
            yield
        finally:
            state.client = None
            state.resolved_project_id = config.project_id
            state.collection_relations.clear()
            await client.aclose()

    write_label = "read-only" if config.read_only else "read-write"
    mode_label = f"{write_label} + provisioning" if config.allow_provisioning else write_label
    if config.database is not None:
        instructions = (
            f"Scoped TerraScale MCP server for database '{config.database}' ({mode_label} mode). "
            "Document and collection operations are bounded to this database; tenant and database directory tools "
            "operate within its project subject to server-side permissions."
        )
    else:
        instructions = (
            f"Scoped TerraScale MCP server for project '{config.project_id}' ({mode_label} mode). "
            "Tenant and database directory operations are bounded to this project subject to server-side permissions."
        )
    server = MCPServer(
        name="terrascale-mcp",
        version="0.1.0",
        instructions=instructions,
        lifespan=_lifespan,
        log_level="WARNING",
    )

    if config.database is not None:
        _register_database_tools(server, config, state, config.database)

    register_tenancy_tools(server, config, state)

    return server


def _register_database_tools(
    server: MCPServer,
    config: TerraScaleMcpConfig,
    state: _RuntimeState,
    database_name: str,
) -> None:
    @server.tool(
        name="database_info",
        description="Return metadata and configured safety bounds for the scoped TerraScale database.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def database_info() -> CallToolResult:
        try:
            db = state.require_client().db(database_name)
            details = await db.get()
            if details.project_id and not state.resolved_project_id:
                state.resolved_project_id = details.project_id
            payload = {
                "projectId": details.project_id,
                "database": details.name,
                "collectionCount": details.collection_count,
                "tier": details.tier,
                "hot": details.hot,
                "localBytes": details.local_bytes,
                "regions": details.regions,
                "readOnly": config.read_only,
                "allowProvisioning": config.allow_provisioning,
                "allowedCollections": sorted(config.allowed_collections) if config.allowed_collections is not None else None,
                "limits": {
                    "maxQueryLimit": config.max_query_limit,
                    "maxBatchIds": config.max_batch_ids,
                    "maxBulkWrite": config.max_bulk_write,
                    "maxOutputBytes": config.max_output_bytes,
                },
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="list_collections",
        description="List collections in the scoped TerraScale database along with their mode and schema summary.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def list_collections() -> CallToolResult:
        try:
            db = state.require_client().db(database_name)
            collections = await db.list_collections()
            if config.allowed_collections is not None:
                collections = [c for c in collections if c.name in config.allowed_collections]
            payload = {
                "database": database_name,
                "count": len(collections),
                "collections": [c.to_dict() for c in collections],
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="describe_collection",
        description="Return the schema definition and index list for one collection in the scoped database.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def describe_collection(collection: str) -> CallToolResult:
        try:
            col_name = validate_collection(collection, config)
            handle = state.require_client().db(database_name).collection(col_name)
            definition, indexes = await asyncio.gather(handle.describe(), handle.list_indexes())
            payload = {
                "database": database_name,
                "collection": definition.to_dict(),
                "indexes": [idx.to_dict() for idx in indexes],
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="get_document",
        description="Fetch a single document by ID from a collection with optional include/select and cache-aware reads.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def get_document(
        collection: str,
        document_id: str,
        include: list[str] | None = None,
        select: list[str] | None = None,
        bypass_cache: bool = False,
    ) -> CallToolResult:
        try:
            col_name = validate_collection(collection, config)
            doc_id = validate_document_id(document_id)
            inc = validate_string_list(include, "include", MAX_INCLUDE_RELATIONS)
            sel = validate_string_list(select, "select", MAX_SELECT_FIELDS)
            await _enforce_allowed_relations(state, config, database_name, col_name, include=inc)
            handle = state.require_client().db(database_name).collection(col_name)
            res = await handle.get_with_cache(doc_id, include=inc, select=sel, options=_read_options(bypass_cache))
            payload = {
                "collection": col_name,
                "document": res.value.to_dict(),
                "cache": _cache_summary(res.cache),
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="get_documents",
        description="Batch-fetch multiple documents by ID in a single cache-aware query, preserving requested order.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def get_documents(
        collection: str,
        document_ids: list[str],
        include: list[str] | None = None,
        select: list[str] | None = None,
        bypass_cache: bool = False,
    ) -> CallToolResult:
        try:
            col_name = validate_collection(collection, config)
            if not isinstance(document_ids, list) or len(document_ids) == 0:
                raise ValueError(f"document_ids must contain between 1 and {config.max_batch_ids} IDs.")
            if len(document_ids) > config.max_batch_ids:
                raise ValueError(f"document_ids accepts at most {config.max_batch_ids} IDs per call.")
            validated_ids = [validate_document_id(item) for item in document_ids]
            inc = validate_string_list(include, "include", MAX_INCLUDE_RELATIONS)
            sel = validate_string_list(select, "select", MAX_SELECT_FIELDS)
            await _enforce_allowed_relations(state, config, database_name, col_name, include=inc)
            handle = state.require_client().db(database_name).collection(col_name)
            res = await handle.get_many_with_cache(
                validated_ids,
                include=inc,
                select=sel,
                options=_read_options(bypass_cache),
            )
            missing = [doc_id for doc_id, doc in zip(validated_ids, res.value) if doc is None]
            payload = {
                "collection": col_name,
                "requested": len(validated_ids),
                "found": len(validated_ids) - len(missing),
                "missing": missing,
                "items": [doc.to_dict() if doc is not None else None for doc in res.value],
                "cache": _cache_summary(res.cache),
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="query_documents",
        description="Run a bounded, cache-aware query with optional where filter, sort, include, select, limit, offset, or cursor.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def query_documents(
        collection: str,
        where: dict[str, Any] | None = None,
        sort: list[str] | None = None,
        include: list[str] | None = None,
        select: list[str] | None = None,
        limit: int | None = None,
        offset: int | None = None,
        cursor: str | None = None,
        include_total: bool = False,
        bypass_cache: bool = False,
    ) -> CallToolResult:
        try:
            col_name = validate_collection(collection, config)
            checked_where = validate_where(where)
            checked_sort = validate_sort(sort)
            inc = validate_string_list(include, "include", MAX_INCLUDE_RELATIONS)
            sel = validate_string_list(select, "select", MAX_SELECT_FIELDS)
            checked_limit = validate_limit(limit, min(20, config.max_query_limit), config.max_query_limit)
            checked_offset = validate_offset(offset)
            await _enforce_allowed_relations(state, config, database_name, col_name, include=inc, where=checked_where)
            req: dict[str, Any] = {"limit": checked_limit, "includeTotal": bool(include_total)}
            if checked_where is not None:
                req["where"] = resolve_filter(checked_where)
            if checked_sort:
                req["sort"] = to_sort_specs(checked_sort)
            if inc:
                req["include"] = [to_include_spec(rel) for rel in inc]
            if sel:
                req["select"] = sel
            if checked_offset is not None:
                req["offset"] = checked_offset
            if cursor:
                req["cursor"] = cursor
            handle = state.require_client().db(database_name).collection(col_name)
            res = await handle.run_query_with_cache(req, options=_read_options(bypass_cache))
            payload = {
                "collection": col_name,
                **res.value.to_dict(),
                "cache": _cache_summary(res.cache),
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="count_documents",
        description="Count documents in a collection, optionally narrowed by a where filter, using cache-aware GET reads.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def count_documents(
        collection: str,
        where: dict[str, Any] | None = None,
        bypass_cache: bool = False,
    ) -> CallToolResult:
        try:
            col_name = validate_collection(collection, config)
            checked_where = validate_where(where)
            await _enforce_allowed_relations(state, config, database_name, col_name, where=checked_where)
            handle = state.require_client().db(database_name).collection(col_name)
            res = await handle.count_with_cache(checked_where, options=_read_options(bypass_cache))
            payload = {
                "collection": col_name,
                "count": res.value,
                "cache": _cache_summary(res.cache),
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="search_documents",
        description="Run a bounded full-text search across searchable fields in a collection with optional where filter.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def search_documents(
        collection: str,
        query: str,
        where: dict[str, Any] | None = None,
        include: list[str] | None = None,
        select: list[str] | None = None,
        limit: int | None = None,
        offset: int | None = None,
        include_total: bool = False,
        bypass_cache: bool = False,
    ) -> CallToolResult:
        try:
            col_name = validate_collection(collection, config)
            checked_query = validate_search_query(query)
            checked_where = validate_where(where)
            inc = validate_string_list(include, "include", MAX_INCLUDE_RELATIONS)
            sel = validate_string_list(select, "select", MAX_SELECT_FIELDS)
            checked_limit = validate_limit(limit, min(20, config.max_query_limit), config.max_query_limit)
            checked_offset = validate_offset(offset)
            await _enforce_allowed_relations(state, config, database_name, col_name, include=inc, where=checked_where)
            handle = state.require_client().db(database_name).collection(col_name)
            res = await handle.search_with_cache(
                checked_query,
                where=checked_where,
                include=inc,
                select=sel,
                limit=checked_limit,
                offset=checked_offset,
                include_total=bool(include_total),
                options=_read_options(bypass_cache),
            )
            payload = {
                "collection": col_name,
                **res.value.to_dict(),
                "cache": _cache_summary(res.cache),
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="vector_search",
        description="Run a bounded vector similarity search on an embedding field in a collection with optional where filter.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def vector_search(
        collection: str,
        field: str,
        vector: list[float],
        where: dict[str, Any] | None = None,
        limit: int | None = None,
    ) -> CallToolResult:
        try:
            col_name = validate_collection(collection, config)
            checked_field = validate_vector_field(field)
            checked_vector = validate_vector(vector)
            checked_where = validate_where(where)
            checked_limit = validate_limit(limit, min(10, config.max_query_limit), config.max_query_limit)
            await _enforce_allowed_relations(state, config, database_name, col_name, where=checked_where)
            handle = state.require_client().db(database_name).collection(col_name)
            res = await handle.vector_search(
                checked_field,
                checked_vector,
                where=checked_where,
                limit=checked_limit,
            )
            payload = {"collection": col_name, "field": checked_field, **res.to_dict()}
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="aggregate_documents",
        description="Run a bounded aggregation (group_by and count/sum/avg/min/max metrics) over a collection.",
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def aggregate_documents(
        collection: str,
        where: dict[str, Any] | None = None,
        group_by: list[str] | None = None,
        metrics: list[dict[str, Any]] | None = None,
    ) -> CallToolResult:
        try:
            col_name = validate_collection(collection, config)
            checked_where = validate_where(where)
            checked_group = validate_string_list(group_by, "group_by", MAX_AGGREGATE_GROUP_BY)
            checked_metrics = validate_metrics(metrics)
            await _enforce_allowed_relations(state, config, database_name, col_name, where=checked_where)
            handle = state.require_client().db(database_name).collection(col_name)
            res = await handle.aggregate(where=checked_where, group_by=checked_group, metrics=checked_metrics)
            payload = {"collection": col_name, **res.to_dict()}
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    if not config.read_only:

        def _require_writable() -> None:
            if config.read_only:
                raise ValueError("Server is running in read-only mode.")

        @server.tool(
            name="insert_document",
            description="Insert a single JSON object document into a collection (requires --allow-writes).",
            annotations=_WRITE_ANNOTATIONS,
            structured_output=False,
        )
        async def insert_document(collection: str, data: dict[str, Any]) -> CallToolResult:
            try:
                _require_writable()
                col_name = validate_collection(collection, config)
                payload_doc = validate_document_object(data, "data")
                handle = state.require_client().db(database_name).collection(col_name)
                created = await handle.insert(payload_doc)
                return tool_write_ok(
                    {"collection": col_name, "document": created.to_dict()},
                    _document_receipt(col_name, created),
                    config,
                )
            except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
                return tool_error(exc, config)

        @server.tool(
            name="update_document",
            description="Partially update one document by ID with optional unset fields and expected_updated_at check.",
            annotations=_WRITE_ANNOTATIONS,
            structured_output=False,
        )
        async def update_document(
            collection: str,
            document_id: str,
            patch: dict[str, Any],
            unset: list[str] | None = None,
            expected_updated_at: str | None = None,
        ) -> CallToolResult:
            try:
                _require_writable()
                col_name = validate_collection(collection, config)
                doc_id = validate_document_id(document_id)
                checked_patch = validate_document_object(patch, "patch")
                checked_unset = validate_string_list(unset, "unset", MAX_SELECT_FIELDS)
                handle = state.require_client().db(database_name).collection(col_name)
                updated = await handle.update(
                    doc_id,
                    checked_patch,
                    unset=checked_unset,
                    expected_updated_at=expected_updated_at,
                )
                return tool_write_ok(
                    {"collection": col_name, "document": updated.to_dict()},
                    _document_receipt(col_name, updated),
                    config,
                )
            except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
                return tool_error(exc, config)

        @server.tool(
            name="upsert_document",
            description="Create or replace one document by ID with optional expected_updated_at check.",
            annotations=_UPSERT_ANNOTATIONS,
            structured_output=False,
        )
        async def upsert_document(
            collection: str,
            document_id: str,
            data: dict[str, Any],
            expected_updated_at: str | None = None,
        ) -> CallToolResult:
            try:
                _require_writable()
                col_name = validate_collection(collection, config)
                doc_id = validate_document_id(document_id)
                payload_doc = validate_document_object(data, "data")
                handle = state.require_client().db(database_name).collection(col_name)
                stored = await handle.upsert(doc_id, payload_doc, expected_updated_at=expected_updated_at)
                return tool_write_ok(
                    {"collection": col_name, "document": stored.to_dict()},
                    _document_receipt(col_name, stored),
                    config,
                )
            except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
                return tool_error(exc, config)

        @server.tool(
            name="delete_document",
            description="Delete one document by ID with optional expected_updated_at optimistic concurrency check.",
            annotations=_DELETE_ANNOTATIONS,
            structured_output=False,
        )
        async def delete_document(
            collection: str,
            document_id: str,
            expected_updated_at: str | None = None,
        ) -> CallToolResult:
            try:
                _require_writable()
                col_name = validate_collection(collection, config)
                doc_id = validate_document_id(document_id)
                handle = state.require_client().db(database_name).collection(col_name)
                deleted = await handle.delete(doc_id, expected_updated_at=expected_updated_at)
                return tool_ok({"collection": col_name, **deleted.to_dict()}, config)
            except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
                return tool_error(exc, config)

        @server.tool(
            name="bulk_insert_documents",
            description="Atomically insert a bounded batch of JSON object documents into a collection.",
            annotations=_WRITE_ANNOTATIONS,
            structured_output=False,
        )
        async def bulk_insert_documents(collection: str, documents: list[dict[str, Any]]) -> CallToolResult:
            try:
                _require_writable()
                col_name = validate_collection(collection, config)
                checked = validate_bulk_documents(documents, config.max_bulk_write)
                handle = state.require_client().db(database_name).collection(col_name)
                res = await handle.bulk_insert(checked)
                return tool_write_ok(
                    {"collection": col_name, **res.to_dict()},
                    {
                        "collection": col_name,
                        "count": res.count,
                        "ids": [item.id for item in res.items],
                        "truncated": True,
                    },
                    config,
                    minimal_payload={
                        "collection": col_name,
                        "count": res.count,
                        "truncated": True,
                    },
                )
            except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
                return tool_error(exc, config)
