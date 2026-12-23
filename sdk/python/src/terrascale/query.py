from __future__ import annotations

from collections.abc import (
    AsyncIterator,
    Awaitable,
    Callable,
    Iterator,
    Mapping,
    Sequence,
)
from dataclasses import dataclass, replace
from typing import TYPE_CHECKING, Any

from .canonical import to_include_spec, to_select_entry, to_sort_spec
from .errors import TerraScaleError
from .filter import combine, comparison, resolve_filter, to_expression
from .live import AsyncQueryWatch, LiveTarget, QueryWatch
from .models import CachedReadResult, QueryResponse, StoredDocument
from .transport import AsyncTransport, RequestOptions, SyncTransport

if TYPE_CHECKING:
    from typing_extensions import Self


@dataclass(frozen=True)
class QueryState:
    where: dict[str, Any] | None = None
    sort: tuple[dict[str, Any], ...] = ()
    include: tuple[dict[str, Any], ...] = ()
    select: tuple[str | dict[str, Any], ...] | None = None
    limit: int | None = None
    offset: int | None = None
    cursor: str | None = None
    include_total: bool | None = None

    def to_request(self) -> dict[str, Any]:
        req: dict[str, Any] = {}
        if self.where is not None:
            req["where"] = self.where
        if self.sort:
            req["sort"] = list(self.sort)
        if self.include:
            req["include"] = list(self.include)
        if self.select is not None:
            req["select"] = list(self.select)
        if self.limit is not None:
            req["limit"] = self.limit
        if self.offset is not None:
            req["offset"] = self.offset
        if self.cursor is not None:
            req["cursor"] = self.cursor
        if self.include_total is not None:
            req["includeTotal"] = self.include_total
        return req


class _BaseQueryBuilder:
    def __init__(self, state: QueryState | None = None) -> None:
        self._state = state or QueryState()

    def _clone(self, state: QueryState) -> Self:
        raise NotImplementedError

    def _with(self, **changes: Any) -> Self:
        return self._clone(replace(self._state, **changes))

    def _and(self, node: dict[str, Any]) -> Self:
        return self._with(where=combine("And", self._state.where, node))

    def where(self, filter_or_field: Mapping[str, Any] | str, op: str | None = None, value: Any = None) -> Self:
        if isinstance(filter_or_field, Mapping):
            return self._and(resolve_filter(filter_or_field))
        if op is None:
            raise TerraScaleError("invalid", "validation_error", "where(field, op, value) requires an operator.")
        return self._and(comparison(filter_or_field, op, value))

    def and_(self, filter_or_field: Mapping[str, Any] | str, op: str | None = None, value: Any = None) -> Self:
        return self.where(filter_or_field, op, value)

    def or_(self, filter_or_field: Mapping[str, Any] | str, op: str | None = None, value: Any = None) -> Self:
        if isinstance(filter_or_field, Mapping):
            node = resolve_filter(filter_or_field)
        else:
            if op is None:
                raise TerraScaleError("invalid", "validation_error", "or_(field, op, value) requires an operator.")
            node = comparison(filter_or_field, op, value)
        return self._with(where=combine("Or", self._state.where, node))

    def not_(self, where_filter: Mapping[str, Any]) -> Self:
        return self._and({"op": "Not", "children": [resolve_filter(where_filter)]})

    def where_relation(self, relation: str, where: Mapping[str, Any] | None = None) -> Self:
        if where is None:
            return self._and({"op": "Relation", "relationName": relation})
        return self._and({"op": "Relation", "relationName": relation, "relationFilter": resolve_filter(where)})

    def where_eq(self, field: str, value: Any) -> Self:
        return self._and(comparison(field, "eq", value))

    def where_neq(self, field: str, value: Any) -> Self:
        return self._and(comparison(field, "neq", value))

    def where_gt(self, field: str, value: Any) -> Self:
        return self._and(comparison(field, "gt", value))

    def where_gte(self, field: str, value: Any) -> Self:
        return self._and(comparison(field, "gte", value))

    def where_lt(self, field: str, value: Any) -> Self:
        return self._and(comparison(field, "lt", value))

    def where_lte(self, field: str, value: Any) -> Self:
        return self._and(comparison(field, "lte", value))

    def where_in(self, field: str, values: Sequence[Any]) -> Self:
        return self._and(comparison(field, "in", list(values)))

    def where_not_in(self, field: str, values: Sequence[Any]) -> Self:
        return self._and(comparison(field, "notIn", list(values)))

    def where_contains(self, field: str, value: str) -> Self:
        return self._and(comparison(field, "contains", value))

    def where_icontains(self, field: str, value: str) -> Self:
        return self._and(comparison(field, "iContains", value))

    def where_starts_with(self, field: str, value: str) -> Self:
        return self._and(comparison(field, "startsWith", value))

    def where_ends_with(self, field: str, value: str) -> Self:
        return self._and(comparison(field, "endsWith", value))

    def where_array_contains(self, field: str, value: Any) -> Self:
        return self._and(comparison(field, "arrayContains", value))

    def where_is_null(self, field: str) -> Self:
        return self._and(comparison(field, "isNull", True))

    def where_is_not_null(self, field: str) -> Self:
        return self._and(comparison(field, "isNull", False))

    def where_exists(self, field: str, present: bool = True) -> Self:
        return self._and(comparison(field, "exists", present))

    def include(
        self,
        relation: str,
        *,
        as_: str | None = None,
        where: Mapping[str, Any] | None = None,
        sort: Sequence[str | Mapping[str, Any]] | None = None,
        limit: int | None = None,
        include: Sequence[str | Mapping[str, Any]] | None = None,
    ) -> Self:
        spec_input: dict[str, Any] = {"relation": relation}
        if as_ is not None:
            spec_input["as"] = as_
        if where is not None:
            spec_input["where"] = where
        if sort is not None:
            spec_input["sort"] = list(sort)
        if limit is not None:
            spec_input["limit"] = limit
        if include is not None:
            spec_input["include"] = list(include)
        spec = to_include_spec(spec_input)
        return self._with(include=(*self._state.include, spec))

    def sort(self, field: str, direction: str | None = None) -> Self:
        if direction is None:
            spec = to_sort_spec(field)
        else:
            trimmed = field.strip()
            normalized_field = trimmed[1:] if trimmed.startswith(("-", "+")) else trimmed
            spec = to_sort_spec({"field": normalized_field, "direction": direction})
        return self._with(sort=(*self._state.sort, spec))

    def sort_expr(self, expr: Mapping[str, Any], direction: str | None = None) -> Self:
        spec = to_sort_spec({"expr": to_expression(expr), "direction": direction or "asc"})
        return self._with(sort=(*self._state.sort, spec))

    def select(self, *fields: str | Mapping[str, Any]) -> Self:
        return self._with(select=tuple(to_select_entry(field) for field in fields))

    def select_expr(self, as_: str, expr: Mapping[str, Any]) -> Self:
        entry = to_select_entry({"as": as_, "expr": expr})
        return self._with(select=(*(self._state.select or ()), entry))

    def limit(self, value: int) -> Self:
        return self._with(limit=value)

    def offset(self, value: int) -> Self:
        return self._with(offset=value)

    def cursor(self, value: str | None) -> Self:
        return self._with(cursor=value if value else None)

    def include_total(self, value: bool = True) -> Self:
        return self._with(include_total=value)

    def to_request(self) -> dict[str, Any]:
        return self._state.to_request()


class QueryBuilder(_BaseQueryBuilder):
    def __init__(
        self,
        executor: Callable[[dict[str, Any], RequestOptions | None], CachedReadResult[QueryResponse]],
        state: QueryState | None = None,
        live: tuple[SyncTransport, LiveTarget] | None = None,
    ) -> None:
        super().__init__(state)
        self._executor = executor
        self._live = live

    def _clone(self, state: QueryState) -> QueryBuilder:
        return QueryBuilder(self._executor, state, self._live)

    def watch(self, options: RequestOptions | None = None) -> QueryWatch:
        if self._live is None:
            raise TerraScaleError("invalid", "live_unavailable", "This query is not bound to a collection and cannot be watched.")
        transport, target = self._live
        return QueryWatch(transport, target, self.to_request(), options)

    def run_with_cache(self, options: RequestOptions | None = None) -> CachedReadResult[QueryResponse]:
        return self._executor(self.to_request(), options)

    def run(self, options: RequestOptions | None = None) -> QueryResponse:
        return self.run_with_cache(options).value

    def first(self, options: RequestOptions | None = None) -> StoredDocument | None:
        page = self._with(limit=1, include_total=False).run(options)
        return page.items[0] if page.items else None

    def iter_pages(self, options: RequestOptions | None = None) -> Iterator[QueryResponse]:
        seen: set[str] = set()
        cursor = self._state.cursor
        if cursor:
            seen.add(cursor)
        first_page = True
        while True:
            builder = self if first_page else self._with(offset=None, cursor=cursor, include_total=False)
            first_page = False
            page = builder.run(options)
            yield page
            next_cursor = page.next_cursor
            if not next_cursor:
                return
            if next_cursor in seen:
                raise TerraScaleError(
                    "parse",
                    "invalid_cursor",
                    "The server returned a next cursor that was already requested; paging stopped.",
                )
            seen.add(next_cursor)
            cursor = next_cursor

    def iter_items(self, options: RequestOptions | None = None) -> Iterator[StoredDocument]:
        for page in self.include_total(False).iter_pages(options):
            yield from page.items


class AsyncQueryBuilder(_BaseQueryBuilder):
    def __init__(
        self,
        executor: Callable[[dict[str, Any], RequestOptions | None], Awaitable[CachedReadResult[QueryResponse]]],
        state: QueryState | None = None,
        live: tuple[AsyncTransport, LiveTarget] | None = None,
    ) -> None:
        super().__init__(state)
        self._executor = executor
        self._live = live

    def _clone(self, state: QueryState) -> AsyncQueryBuilder:
        return AsyncQueryBuilder(self._executor, state, self._live)

    def watch(self, options: RequestOptions | None = None) -> AsyncQueryWatch:
        if self._live is None:
            raise TerraScaleError("invalid", "live_unavailable", "This query is not bound to a collection and cannot be watched.")
        transport, target = self._live
        return AsyncQueryWatch(transport, target, self.to_request(), options)

    async def run_with_cache(self, options: RequestOptions | None = None) -> CachedReadResult[QueryResponse]:
        return await self._executor(self.to_request(), options)

    async def run(self, options: RequestOptions | None = None) -> QueryResponse:
        return (await self.run_with_cache(options)).value

    async def first(self, options: RequestOptions | None = None) -> StoredDocument | None:
        page = await self._with(limit=1, include_total=False).run(options)
        return page.items[0] if page.items else None

    async def iter_pages(self, options: RequestOptions | None = None) -> AsyncIterator[QueryResponse]:
        seen: set[str] = set()
        cursor = self._state.cursor
        if cursor:
            seen.add(cursor)
        first_page = True
        while True:
            builder = self if first_page else self._with(offset=None, cursor=cursor, include_total=False)
            first_page = False
            page = await builder.run(options)
            yield page
            next_cursor = page.next_cursor
            if not next_cursor:
                return
            if next_cursor in seen:
                raise TerraScaleError(
                    "parse",
                    "invalid_cursor",
                    "The server returned a next cursor that was already requested; paging stopped.",
                )
            seen.add(next_cursor)
            cursor = next_cursor

    async def iter_items(self, options: RequestOptions | None = None) -> AsyncIterator[StoredDocument]:
        async for page in self.include_total(False).iter_pages(options):
            for item in page.items:
                yield item
