from __future__ import annotations

import asyncio
from typing import Any, Protocol

from mcp.server.mcpserver import MCPServer
from mcp.types import CallToolResult, ToolAnnotations
from terrascale import AsyncTerraScaleClient, TerraScaleError
from terrascale.paths import path_of

from .config import TerraScaleMcpConfig
from .safety import (
    MAX_CURSOR_CHARS,
    MAX_DIRECTORY_SEARCH_CHARS,
    MAX_DISPLAY_NAME_CHARS,
    MAX_EXTERNAL_ID_CHARS,
    MAX_TENANT_SEARCH_CHARS,
    tool_error,
    tool_ok,
    validate_bool_flag,
    validate_bounded_text,
    validate_identifier_name,
    validate_limit,
    validate_optional_bounded_text,
    validate_optional_identifier_name,
    validate_optional_scope_key,
    validate_optional_tenant_id,
    validate_path_identifier,
    validate_positive_int,
    validate_regions,
    validate_scope_key,
    validate_tenant_attributes,
    validate_tenant_id,
)

_READ_ONLY_ANNOTATIONS = ToolAnnotations(
    read_only_hint=True,
    destructive_hint=False,
    idempotent_hint=True,
    open_world_hint=False,
)

_ENSURE_ANNOTATIONS = ToolAnnotations(
    read_only_hint=False,
    destructive_hint=False,
    idempotent_hint=True,
    open_world_hint=False,
)


class TenancyRuntime(Protocol):
    def require_client(self) -> AsyncTerraScaleClient: ...

    async def resolve_project_id(self) -> str: ...


def _expect_object(raw: Any, label: str) -> dict[str, Any]:
    if not isinstance(raw, dict):
        raise TerraScaleError("parse", "parse_error", f"Expected a JSON object for {label}.")
    return raw


def _expect_page_items(raw: Any, label: str) -> tuple[list[Any], str | None, dict[str, Any]]:
    obj = _expect_object(raw, label)
    items = obj.get("items")
    if not isinstance(items, list):
        raise TerraScaleError("parse", "parse_error", f'Expected an "items" array in {label}.')
    raw_cursor = obj.get("nextCursor")
    next_cursor = raw_cursor if isinstance(raw_cursor, str) and raw_cursor else None
    return items, next_cursor, obj


def _build_directory_payload(raw: Any) -> dict[str, Any]:
    items, next_cursor, obj = _expect_page_items(raw, "database directory response")
    payload: dict[str, Any] = {"items": items}
    if next_cursor is not None:
        payload["nextCursor"] = next_cursor
    total = obj.get("total")
    if total is not None:
        payload["total"] = total
    return payload


def register_tenancy_tools(
    server: MCPServer,
    config: TerraScaleMcpConfig,
    runtime: TenancyRuntime,
) -> None:
    @server.tool(
        name="list_tenants",
        description=(
            "List tenants in the scoped project ordered by name with optional search "
            "(display name prefix, exact external ID, or tenant ID), type filter, limit, and cursor pagination. "
            "Requires project admin permissions on the server."
        ),
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def list_tenants(
        search: str | None = None,
        type: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
    ) -> CallToolResult:
        try:
            checked_search = validate_optional_bounded_text(search, "search", MAX_TENANT_SEARCH_CHARS)
            checked_type = validate_optional_scope_key(type, "type", lowercase=False)
            checked_limit = validate_limit(limit, min(50, config.max_query_limit), config.max_query_limit)
            checked_cursor = validate_optional_bounded_text(cursor, "cursor", MAX_CURSOR_CHARS)
            project_id = await runtime.resolve_project_id()
            client = runtime.require_client()
            raw = await client._transport.json(
                "GET",
                path_of("projects", project_id, "tenants"),
                query={
                    "search": checked_search,
                    "type": checked_type,
                    "limit": str(checked_limit),
                    "cursor": checked_cursor,
                },
            )
            items, next_cursor, _ = _expect_page_items(raw, "tenant list response")
            payload: dict[str, Any] = {
                "projectId": project_id,
                "items": items,
            }
            if next_cursor is not None:
                payload["nextCursor"] = next_cursor
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="list_database_directory",
        description=(
            "List databases in the scoped project directory with bounded cursor pagination and optional filters "
            "(search, tenant_id, across_tenants, environment, service, template, version, state). "
            "API keys need read scope for the directory and both read and admin scopes for tenant filters."
        ),
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def list_database_directory(
        search: str | None = None,
        tenant_id: str | None = None,
        across_tenants: bool = False,
        environment: str | None = None,
        service: str | None = None,
        template: str | None = None,
        version: int | None = None,
        state: str | None = None,
        limit: int | None = None,
        cursor: str | None = None,
    ) -> CallToolResult:
        try:
            checked_across = validate_bool_flag(across_tenants, "across_tenants")
            checked_tenant_id = validate_optional_tenant_id(tenant_id)
            if checked_across and checked_tenant_id is not None:
                raise ValueError("across_tenants cannot be combined with tenant_id.")
            checked_search = validate_optional_bounded_text(search, "search", MAX_DIRECTORY_SEARCH_CHARS)
            checked_env = validate_optional_scope_key(environment, "environment", lowercase=True)
            checked_service = validate_optional_scope_key(service, "service", lowercase=True)
            checked_template = validate_optional_identifier_name(template, "template")
            checked_version = validate_positive_int(version, "version")
            if checked_version is not None and checked_template is None:
                raise ValueError("version requires template.")
            checked_state = validate_optional_scope_key(state, "state", lowercase=True)
            checked_limit = validate_limit(limit, min(50, config.max_query_limit), config.max_query_limit)
            checked_cursor = validate_optional_bounded_text(cursor, "cursor", MAX_CURSOR_CHARS)
            project_id = await runtime.resolve_project_id()
            client = runtime.require_client()
            raw = await client._transport.json(
                "GET",
                path_of("projects", project_id, "database-directory"),
                query={
                    "search": checked_search,
                    "tenantId": checked_tenant_id,
                    "environment": checked_env,
                    "service": checked_service,
                    "limit": str(checked_limit),
                    "cursor": checked_cursor,
                    "acrossTenants": "true" if checked_across else None,
                    "template": checked_template,
                    "version": str(checked_version) if checked_version is not None else None,
                    "state": checked_state,
                },
            )
            payload = {
                "projectId": project_id,
                **_build_directory_payload(raw),
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="get_personal_database",
        description=(
            "Look up a hosted app user's personal database in the scoped project. "
            "Requires project admin permissions on the server."
        ),
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def get_personal_database(
        app: str,
        user_id: str,
        name: str = "main",
        environment: str = "production",
        service: str = "app",
    ) -> CallToolResult:
        try:
            checked_app = validate_path_identifier(app, "app")
            checked_user_id = validate_path_identifier(user_id, "user_id")
            checked_name = validate_identifier_name(name, "name")
            checked_env = validate_scope_key(environment, "environment", lowercase=True)
            checked_service = validate_scope_key(service, "service", lowercase=True)
            project_id = await runtime.resolve_project_id()
            client = runtime.require_client()
            raw = await client._transport.json(
                "GET",
                path_of("projects", project_id, "apps", checked_app, "users", checked_user_id, "database"),
                query={
                    "name": checked_name,
                    "environment": checked_env,
                    "service": checked_service,
                },
            )
            database = _expect_object(raw, "personal database response")
            payload = {
                "projectId": project_id,
                "app": checked_app,
                "userId": checked_user_id,
                "database": database,
            }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    @server.tool(
        name="get_tenant",
        description=(
            "Inspect one tenant by ID in the scoped project, optionally including a bounded page of its databases. "
            "API keys need admin scope. Including databases also requires read scope."
        ),
        annotations=_READ_ONLY_ANNOTATIONS,
        structured_output=False,
    )
    async def get_tenant(
        tenant_id: str,
        include_databases: bool = False,
        databases_limit: int | None = None,
    ) -> CallToolResult:
        try:
            checked_tenant_id = validate_tenant_id(tenant_id)
            checked_include = validate_bool_flag(include_databases, "include_databases")
            if databases_limit is not None and not checked_include:
                raise ValueError("databases_limit requires include_databases=true.")
            checked_db_limit = (
                validate_limit(databases_limit, min(20, config.max_query_limit), config.max_query_limit)
                if checked_include
                else None
            )
            project_id = await runtime.resolve_project_id()
            client = runtime.require_client()
            if checked_include and checked_db_limit is not None:
                tenant_result, databases_result = await asyncio.gather(
                    client._transport.json(
                        "GET",
                        path_of("projects", project_id, "tenants", checked_tenant_id),
                    ),
                    client._transport.json(
                        "GET",
                        path_of("projects", project_id, "database-directory"),
                        query={
                            "tenantId": checked_tenant_id,
                            "limit": str(checked_db_limit),
                        },
                    ),
                    return_exceptions=True,
                )
                if isinstance(tenant_result, BaseException):
                    raise tenant_result
                if isinstance(databases_result, BaseException):
                    raise databases_result
                tenant = _expect_object(tenant_result, "tenant response")
                payload: dict[str, Any] = {
                    "projectId": project_id,
                    "tenant": tenant,
                    "databases": _build_directory_payload(databases_result),
                }
            else:
                raw_tenant = await client._transport.json(
                    "GET",
                    path_of("projects", project_id, "tenants", checked_tenant_id),
                )
                tenant = _expect_object(raw_tenant, "tenant response")
                payload = {
                    "projectId": project_id,
                    "tenant": tenant,
                }
            return tool_ok(payload, config)
        except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
            return tool_error(exc, config)

    if config.allow_provisioning:

        def _require_provisioning() -> None:
            if not config.allow_provisioning:
                raise ValueError("Server provisioning tools are disabled (enable --allow-provisioning).")

        @server.tool(
            name="ensure_tenant",
            description=(
                "Idempotently create or return a tenant by type and external_id in the scoped project "
                "(requires --allow-provisioning and project admin permissions on the server)."
            ),
            annotations=_ENSURE_ANNOTATIONS,
            structured_output=False,
        )
        async def ensure_tenant(
            type: str,
            external_id: str,
            display_name: str,
            attributes: dict[str, str] | None = None,
        ) -> CallToolResult:
            try:
                _require_provisioning()
                checked_type = validate_scope_key(type, "type", lowercase=False)
                checked_external_id = validate_bounded_text(external_id, "external_id", MAX_EXTERNAL_ID_CHARS)
                checked_display_name = validate_bounded_text(display_name, "display_name", MAX_DISPLAY_NAME_CHARS)
                checked_attributes = validate_tenant_attributes(attributes)
                project_id = await runtime.resolve_project_id()
                client = runtime.require_client()
                body: dict[str, Any] = {
                    "type": checked_type,
                    "externalId": checked_external_id,
                    "displayName": checked_display_name,
                }
                if checked_attributes is not None:
                    body["attributes"] = checked_attributes
                raw = await client._transport.json(
                    "POST",
                    path_of("projects", project_id, "tenants"),
                    json_body=body,
                    idempotent=True,
                )
                tenant = _expect_object(raw, "ensure tenant response")
                return tool_ok({"projectId": project_id, "tenant": tenant}, config)
            except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
                return tool_error(exc, config)

        @server.tool(
            name="ensure_tenant_database",
            description=(
                "Idempotently create or return a database for a tenant in the scoped project "
                "(requires --allow-provisioning and project admin permissions on the server)."
            ),
            annotations=_ENSURE_ANNOTATIONS,
            structured_output=False,
        )
        async def ensure_tenant_database(
            tenant_id: str,
            name: str,
            environment: str = "production",
            service: str = "app",
            template: str | None = None,
            version: int | None = None,
            regions: list[str] | None = None,
        ) -> CallToolResult:
            try:
                _require_provisioning()
                checked_tenant_id = validate_tenant_id(tenant_id)
                checked_name = validate_identifier_name(name, "name")
                checked_env = validate_scope_key(environment, "environment", lowercase=False)
                checked_service = validate_scope_key(service, "service", lowercase=False)
                checked_template = validate_optional_identifier_name(template, "template")
                checked_version = validate_positive_int(version, "version")
                if checked_template is not None and checked_version is None:
                    raise ValueError("version must be a positive integer when template is provided.")
                if checked_template is None and checked_version is not None:
                    raise ValueError("version requires template.")
                checked_regions = validate_regions(regions)
                project_id = await runtime.resolve_project_id()
                client = runtime.require_client()
                body: dict[str, Any] = {
                    "name": checked_name,
                    "environment": checked_env,
                    "service": checked_service,
                }
                if checked_template is not None:
                    body["template"] = checked_template
                if checked_version is not None:
                    body["version"] = checked_version
                if checked_regions is not None:
                    body["regions"] = checked_regions
                raw = await client._transport.json(
                    "POST",
                    path_of("projects", project_id, "tenants", checked_tenant_id, "databases"),
                    json_body=body,
                    idempotent=True,
                )
                database = _expect_object(raw, "ensure tenant database response")
                return tool_ok(
                    {
                        "projectId": project_id,
                        "tenantId": checked_tenant_id,
                        "database": database,
                    },
                    config,
                )
            except (TerraScaleError, ValueError, TypeError, RuntimeError) as exc:
                return tool_error(exc, config)
