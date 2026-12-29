from __future__ import annotations

from collections.abc import (
    AsyncIterator,
    Awaitable,
    Callable,
    Iterator,
    Mapping,
    Sequence,
)
from typing import TYPE_CHECKING, Any

from .canonical import to_include_spec, to_select_entry, to_sort_spec
from .errors import TerraScaleError
from .filter import SORT_DIRECTION_TO_WIRE, combine, comparison, resolve_filter, to_expression, to_filter_value
from .live import AsyncQueryWatch, LiveTarget, QueryWatch
from .models import CachedReadResult, QueryResponse, StoredDocument
from .transport import AsyncTransport, RequestOptions, SyncTransport

if TYPE_CHECKING:
    from typing_extensions import Self


def _merge_where_and(base: dict[str, Any] | None, and_terms: tuple[dict[str, Any], ...]) -> dict[str, Any] | None:
    if not and_terms:
        return base
    if base is None:
        if len(and_terms) == 1:
            return and_terms[0]
        return {"op": "And", "children": list(and_terms)}
    children = base.get("children")
    if base.get("op") == "And" and type(children) is list:
        merged = list(children)
        merged.extend(and_terms)
        return {"op": "And", "children": merged}
    return {"op": "And", "children": [base, *and_terms]}


def _fast_val(value: Any) -> Any:
    if value is None:
        return None
    t = type(value)
    if t is str or t is int or t is float or t is bool:
        return value
    return to_filter_value(value)


class QueryState:
    __slots__ = (
        "_where",
        "_and",
        "sort",
        "include",
        "select",
        "limit",
        "offset",
        "cursor",
        "include_total",
    )

    def __init__(
        self,
        where: dict[str, Any] | None = None,
        sort: tuple[dict[str, Any], ...] = (),
        include: tuple[dict[str, Any], ...] = (),
        select: tuple[str | dict[str, Any], ...] | None = None,
        limit: int | None = None,
        offset: int | None = None,
        cursor: str | None = None,
        include_total: bool | None = None,
        _and: tuple[dict[str, Any], ...] = (),
    ) -> None:
        self._where = where
        self._and = _and
        self.sort = sort
        self.include = include
        self.select = select
        self.limit = limit
        self.offset = offset
        self.cursor = cursor
        self.include_total = include_total

    @property
    def where(self) -> dict[str, Any] | None:
        return _merge_where_and(self._where, self._and)

    def to_request(self) -> dict[str, Any]:
        req: dict[str, Any] = {}
        w = _merge_where_and(self._where, self._and)
        if w is not None:
            req["where"] = w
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


_EMPTY_STATE = QueryState()


class _BaseQueryBuilder:
    __slots__ = ("_state",)

    def __init__(self, state: QueryState | None = None) -> None:
        self._state = _EMPTY_STATE if state is None else state

    def _clone(self, state: QueryState) -> Self:
        raise NotImplementedError

    def _and(self, node: dict[str, Any]) -> Self:
        s = self._state
        ns = QueryState.__new__(QueryState)
        ns._where = s._where
        ns._and = (*s._and, node) if s._and else (node,)
        ns.sort = s.sort
        ns.include = s.include
        ns.select = s.select
        ns.limit = s.limit
        ns.offset = s.offset
        ns.cursor = s.cursor
        ns.include_total = s.include_total
        return self._clone(ns)

    def _with(self, **changes: Any) -> Self:
        s = self._state
        has_where = "where" in changes
        return self._clone(
            QueryState(
                changes["where"] if has_where else s._where,
                changes["sort"] if "sort" in changes else s.sort,
                changes["include"] if "include" in changes else s.include,
                changes["select"] if "select" in changes else s.select,
                changes["limit"] if "limit" in changes else s.limit,
                changes["offset"] if "offset" in changes else s.offset,
                changes["cursor"] if "cursor" in changes else s.cursor,
                changes["include_total"] if "include_total" in changes else s.include_total,
                () if has_where else s._and,
            )
        )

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
        s = self._state
        flushed = _merge_where_and(s._where, s._and)
        return self._clone(
            QueryState(
                combine("Or", flushed, node),
                s.sort,
                s.include,
                s.select,
                s.limit,
                s.offset,
                s.cursor,
                s.include_total,
                (),
            )
        )

    def not_(self, where_filter: Mapping[str, Any]) -> Self:
        return self._and({"op": "Not", "children": [resolve_filter(where_filter)]})

    def where_relation(self, relation: str, where: Mapping[str, Any] | None = None) -> Self:
        if where is None:
            return self._and({"op": "Relation", "relationName": relation})
        return self._and({"op": "Relation", "relationName": relation, "relationFilter": resolve_filter(where)})

    def where_eq(self, field: str, value: Any) -> Self:
        return self._and({"op": "Eq", "field": field, "value": _fast_val(value)})

    def where_neq(self, field: str, value: Any) -> Self:
        return self._and({"op": "Neq", "field": field, "value": _fast_val(value)})

    def where_gt(self, field: str, value: Any) -> Self:
        return self._and({"op": "Gt", "field": field, "value": _fast_val(value)})

    def where_gte(self, field: str, value: Any) -> Self:
        return self._and({"op": "Gte", "field": field, "value": _fast_val(value)})

    def where_lt(self, field: str, value: Any) -> Self:
        return self._and({"op": "Lt", "field": field, "value": _fast_val(value)})

    def where_lte(self, field: str, value: Any) -> Self:
        return self._and({"op": "Lte", "field": field, "value": _fast_val(value)})

    def where_in(self, field: str, values: Sequence[Any]) -> Self:
        return self._and({"op": "In", "field": field, "value": [_fast_val(v) for v in values]})

    def where_not_in(self, field: str, values: Sequence[Any]) -> Self:
        return self._and({"op": "NotIn", "field": field, "value": [_fast_val(v) for v in values]})

    def where_contains(self, field: str, value: str) -> Self:
        return self._and({"op": "Contains", "field": field, "value": value})

    def where_icontains(self, field: str, value: str) -> Self:
        return self._and({"op": "IContains", "field": field, "value": value})

    def where_starts_with(self, field: str, value: str) -> Self:
        return self._and({"op": "StartsWith", "field": field, "value": value})

    def where_ends_with(self, field: str, value: str) -> Self:
        return self._and({"op": "EndsWith", "field": field, "value": value})

    def where_array_contains(self, field: str, value: Any) -> Self:
        return self._and({"op": "ArrayContains", "field": field, "value": _fast_val(value)})

    def where_is_null(self, field: str) -> Self:
        return self._and({"op": "IsNull", "field": field})

    def where_is_not_null(self, field: str) -> Self:
        return self._and({"op": "IsNull", "field": field, "value": False})

    def where_exists(self, field: str, present: bool = True) -> Self:
        return self._and({"op": "Exists", "field": field, "value": present is not False})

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
        if as_ is None and where is None and sort is None and limit is None and include is None:
            spec: dict[str, Any] = {"relation": relation}
        else:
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
        s = self._state
        return self._clone(
            QueryState(s._where, s.sort, (*s.include, spec) if s.include else (spec,), s.select, s.limit, s.offset, s.cursor, s.include_total, s._and)
        )

    def sort(self, field: str, direction: str | None = None) -> Self:
        if direction is None:
            spec = to_sort_spec(field)
        else:
            trimmed = field if (field and " " < field[0] < "\x7f" and " " < field[-1] < "\x7f") else field.strip()
            if trimmed and (trimmed[0] == "-" or trimmed[0] == "+"):
                trimmed = trimmed[1:]
            dir_wire = "Desc" if direction == "desc" else ("Asc" if direction == "asc" else SORT_DIRECTION_TO_WIRE.get(direction.lower(), "Asc"))
            spec = {"field": trimmed, "direction": dir_wire}
        s = self._state
        ns = QueryState.__new__(QueryState)
        ns._where = s._where
        ns._and = s._and
        ns.sort = (*s.sort, spec) if s.sort else (spec,)
        ns.include = s.include
        ns.select = s.select
        ns.limit = s.limit
        ns.offset = s.offset
        ns.cursor = s.cursor
        ns.include_total = s.include_total
        return self._clone(ns)

    def sort_expr(self, expr: Mapping[str, Any], direction: str | None = None) -> Self:
        spec = to_sort_spec({"expr": to_expression(expr), "direction": direction or "asc"})
        s = self._state
        return self._clone(
            QueryState(s._where, (*s.sort, spec) if s.sort else (spec,), s.include, s.select, s.limit, s.offset, s.cursor, s.include_total, s._and)
        )

    def select(self, *fields: str | Mapping[str, Any]) -> Self:
        s = self._state
        sel = tuple(f if type(f) is str else to_select_entry(f) for f in fields)
        return self._clone(
            QueryState(s._where, s.sort, s.include, sel, s.limit, s.offset, s.cursor, s.include_total, s._and)
        )

    def select_expr(self, as_: str, expr: Mapping[str, Any]) -> Self:
        entry = to_select_entry({"as": as_, "expr": expr})
        s = self._state
        sel = (*s.select, entry) if s.select else (entry,)
        return self._clone(
            QueryState(s._where, s.sort, s.include, sel, s.limit, s.offset, s.cursor, s.include_total, s._and)
        )

    def limit(self, value: int) -> Self:
        s = self._state
        ns = QueryState.__new__(QueryState)
        ns._where = s._where
        ns._and = s._and
        ns.sort = s.sort
        ns.include = s.include
        ns.select = s.select
        ns.limit = value
        ns.offset = s.offset
        ns.cursor = s.cursor
        ns.include_total = s.include_total
        return self._clone(ns)

    def offset(self, value: int) -> Self:
        s = self._state
        ns = QueryState.__new__(QueryState)
        ns._where = s._where
        ns._and = s._and
        ns.sort = s.sort
        ns.include = s.include
        ns.select = s.select
        ns.limit = s.limit
        ns.offset = value
        ns.cursor = s.cursor
        ns.include_total = s.include_total
        return self._clone(ns)

    def cursor(self, value: str | None) -> Self:
        s = self._state
        ns = QueryState.__new__(QueryState)
        ns._where = s._where
        ns._and = s._and
        ns.sort = s.sort
        ns.include = s.include
        ns.select = s.select
        ns.limit = s.limit
        ns.offset = s.offset
        ns.cursor = value if value else None
        ns.include_total = s.include_total
        return self._clone(ns)

    def include_total(self, value: bool = True) -> Self:
        s = self._state
        ns = QueryState.__new__(QueryState)
        ns._where = s._where
        ns._and = s._and
        ns.sort = s.sort
        ns.include = s.include
        ns.select = s.select
        ns.limit = s.limit
        ns.offset = s.offset
        ns.cursor = s.cursor
        ns.include_total = value
        return self._clone(ns)

    def to_request(self) -> dict[str, Any]:
        return self._state.to_request()


class QueryBuilder(_BaseQueryBuilder):
    __slots__ = ("_executor", "_live")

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
        obj = QueryBuilder.__new__(QueryBuilder)
        obj._state = state
        obj._executor = self._executor
        obj._live = self._live
        return obj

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
        s = self._state
        page = self._clone(QueryState(s._where, s.sort, s.include, s.select, 1, s.offset, s.cursor, False, s._and)).run(options)
        return page.items[0] if page.items else None

    def iter_pages(self, options: RequestOptions | None = None) -> Iterator[QueryResponse]:
        seen: set[str] = set()
        s = self._state
        cursor = s.cursor
        if cursor:
            seen.add(cursor)
        first_page = True
        while True:
            builder = self if first_page else self._clone(QueryState(s._where, s.sort, s.include, s.select, s.limit, None, cursor, False, s._and))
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
    __slots__ = ("_executor", "_live")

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
        obj = AsyncQueryBuilder.__new__(AsyncQueryBuilder)
        obj._state = state
        obj._executor = self._executor
        obj._live = self._live
        return obj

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
        s = self._state
        page = await self._clone(QueryState(s._where, s.sort, s.include, s.select, 1, s.offset, s.cursor, False, s._and)).run(options)
        return page.items[0] if page.items else None

    async def iter_pages(self, options: RequestOptions | None = None) -> AsyncIterator[QueryResponse]:
        seen: set[str] = set()
        s = self._state
        cursor = s.cursor
        if cursor:
            seen.add(cursor)
        first_page = True
        while True:
            builder = self if first_page else self._clone(QueryState(s._where, s.sort, s.include, s.select, s.limit, None, cursor, False, s._and))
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
