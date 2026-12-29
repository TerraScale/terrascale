from __future__ import annotations

import asyncio
import json
import math
import unittest
from datetime import datetime, timezone
from urllib.parse import quote, quote_plus

import httpx

from terrascale import (
    AsyncTerraScaleClient,
    Filter,
    QueryBuilder,
    QueryResponse,
    RequestOptions,
    StoredDocument,
    TerraScaleClient,
    TerraScaleError,
    canonical_json,
    is_canonical_filter,
    parse_bookmark,
    resolve_filter,
    try_count_get_params,
    try_query_get_params,
    try_search_get_params,
)
from terrascale.cache import (
    BOOKMARK_HEADER,
    READ_TOKEN_HEADER,
    REGIONS_HEADER,
    AffinityState,
    BookmarkState,
    ETagReadCache,
    ReadTokenCache,
    RegionHintCache,
    bookmark_scope,
    database_route_key,
    eligible_read_project_key,
)
from terrascale.errors import fallback_code, parse_retry_after
from terrascale.live import _Reconnect, _SseByteDecoder, _SseDecoder, _handle, _handle_bytes
from terrascale.models import ReadCacheInfo
from terrascale.paths import append_query, append_segment, form_encode, scoped_path, validate_segment
from terrascale.transport import SyncTransport, TransportConfig


class PathsTest(unittest.TestCase):
    def test_validate_segment_matches_quote(self) -> None:
        for seg in ("abc", "usr_01-a.b~c", "hello world", "a/b", "café", "x%20y", "100%"):
            self.assertEqual(validate_segment(seg), quote(seg, safe=""))
        for bad in ("", ".", "..", "a\\b", "a\nb", "a\x00b", "a\x7fb", "\ud800", "\udfff"):
            with self.assertRaises(TerraScaleError):
                validate_segment(bad)

    def test_form_encode_matches_quote_plus_all_ascii(self) -> None:
        for code in range(128):
            ch = chr(code)
            self.assertEqual(form_encode(ch), quote_plus(ch, safe="*._-"), msg=f"code={code}")
        sample = '{"op":"Eq","field":"a b","value":"café"}'
        self.assertEqual(form_encode(sample), quote_plus(sample, safe="*._-"))

    def test_scoped_and_query_paths(self) -> None:
        self.assertEqual(scoped_path("proj_1", "databases", "main"), "/projects/proj_1/databases/main")
        self.assertEqual(scoped_path(None, "databases", "main"), "/databases/main")
        self.assertEqual(append_segment("/docs", "usr_1"), "/docs/usr_1")
        self.assertEqual(append_query("/docs", None), "/docs")
        self.assertEqual(append_query("/docs", {"a": None}), "/docs")
        self.assertEqual(append_query("/docs", {"limit": "10"}), "/docs?limit=10")
        self.assertEqual(
            append_query("/docs", {"limit": "10", "q": "a b"}),
            "/docs?limit=10&q=a+b",
        )
        self.assertNotEqual(form_encode("abc\n"), "abc\n")


class CacheAndBookmarkTest(unittest.TestCase):
    def test_parse_bookmark_edge_cases(self) -> None:
        parsed = parse_bookmark("node-iad-1:42:100")
        assert parsed is not None
        self.assertEqual((parsed.origin_node, parsed.seq, parsed.hlc), ("node-iad-1", 42, 100))
        trimmed = parse_bookmark("  node:with:colons:7:99\r\n")
        assert trimmed is not None
        self.assertEqual((trimmed.origin_node, trimmed.seq, trimmed.hlc), ("node:with:colons", 7, 99))
        for bad in (None, "", "   ", ":1:2", "n::2", "n:1:", "n:a:2", "n:1:-2", "n:1_0:2", "n:١:2"):
            self.assertIsNone(parse_bookmark(bad), msg=f"bad={bad!r}")

    def test_bookmark_state_lifecycle(self) -> None:
        state = BookmarkState(ttl_seconds=10.0)
        self.assertIsNone(state.for_scope("/main"))
        state.observe(None, "/main")
        self.assertIsNone(state.for_scope("/main"))
        state.observe("n1:1:10", "/main", now=1.0)
        self.assertEqual(state.for_scope("/main", now=2.0), "n1:1:10")
        state.observe("n1:1:10", "/main", now=5.0)
        self.assertEqual(state.for_scope("/main", now=14.0), "n1:1:10")
        self.assertIsNone(state.for_scope("/main", now=16.0))
        state.observe("n1:2:20", "/main", now=20.0)
        state.observe("n1:1:15", "/main", now=21.0)
        self.assertEqual(state.for_scope("/main", now=22.0), "n1:2:20")
        state.set_bookmark("n2:5:50")
        self.assertEqual(state.for_scope("/other", now=22.0), "n2:5:50")
        state.set_bookmark(None)
        self.assertIsNone(state.for_scope("/main", now=22.0))
        self.assertIsNone(state.bookmark)

    def test_scope_and_route_helpers(self) -> None:
        self.assertEqual(bookmark_scope("/databases/main/collections/users"), "/main")
        self.assertEqual(bookmark_scope("/projects/p1/databases/main/collections/users"), "p1/main")
        self.assertEqual(bookmark_scope("/projects/a?b/databases/main"), "")
        self.assertEqual(bookmark_scope("/databases/main?x=1"), "/main")
        self.assertEqual(bookmark_scope("/health"), "")
        self.assertEqual(database_route_key("/databases/main/collections/users"), "/main")
        self.assertEqual(database_route_key("/projects/p%201/databases/d%202/x"), "p 1/d 2")
        self.assertEqual(database_route_key("/health"), None)
        self.assertEqual(eligible_read_project_key("GET", "/databases/main/collections/users/documents"), "")
        self.assertEqual(eligible_read_project_key("GET", "/databases/main/collections/users/documents/id1"), "")
        self.assertEqual(eligible_read_project_key("GET", "/databases/main/collections/users/count"), "")
        self.assertEqual(eligible_read_project_key("GET", "/databases/main/collections/users/search"), "")
        self.assertIsNone(eligible_read_project_key("GET", "/databases/main/collections/users/documents/a/b"))
        self.assertIsNone(eligible_read_project_key("POST", "/databases/main/collections/users/documents"))
        self.assertEqual(eligible_read_project_key("GET", "/projects/p%201/databases/main/collections/u/documents"), "p 1")

    def test_caches_empty_fast_paths(self) -> None:
        rt = ReadTokenCache()
        self.assertIsNone(rt.get("p1"))
        rt.observe(None, False)
        rt.clear()
        rh = RegionHintCache("https://api.terrascale.dev")
        self.assertIsNone(rh.get("/main"))
        rh.observe("/main", "iad")
        self.assertEqual(rh.get("/main"), "https://iad.api.terrascale.dev")
        rh.evict("/main", "https://iad.api.terrascale.dev")
        self.assertIsNone(rh.get("/main"))
        ec = ETagReadCache()
        self.assertIsNone(ec.get(1, "https://x"))
        ec.delete(1, "https://x")
        aff = AffinityState()
        self.assertIsNone(aff.value)
        aff.observe("GET", "abc.9999999999")
        self.assertIsNone(aff.value)
        aff.observe("POST", "abc.9999999999")
        self.assertEqual(aff.value, "abc.9999999999")


class FilterQueryCanonicalTest(unittest.TestCase):
    def test_query_builder_immutability_and_flattening(self) -> None:
        base = QueryBuilder(lambda req, opts: None).where_eq("a", 1)
        b1 = base.where_gt("b", 2).where_in("c", ["x", "y"]).sort("createdAt", "desc").limit(10)
        b2 = base.where_eq("d", 4).or_("e", "eq", 5)
        self.assertEqual(base.to_request(), {"where": {"op": "Eq", "field": "a", "value": 1}})
        self.assertEqual(
            b1.to_request(),
            {
                "where": {
                    "op": "And",
                    "children": [
                        {"op": "Eq", "field": "a", "value": 1},
                        {"op": "Gt", "field": "b", "value": 2},
                        {"op": "In", "field": "c", "value": ["x", "y"]},
                    ],
                },
                "sort": [{"field": "createdAt", "direction": "Desc"}],
                "limit": 10,
            },
        )
        self.assertEqual(
            b2.to_request(),
            {
                "where": {
                    "op": "Or",
                    "children": [
                        {
                            "op": "And",
                            "children": [
                                {"op": "Eq", "field": "a", "value": 1},
                                {"op": "Eq", "field": "d", "value": 4},
                            ],
                        },
                        {"op": "Eq", "field": "e", "value": 5},
                    ],
                }
            },
        )
        self.assertEqual(b1._state.where["op"], "And")

    def test_filter_and_canonical_json(self) -> None:
        resolved = resolve_filter({"status": "active", "age": {"$gte": 21}})
        self.assertTrue(is_canonical_filter(resolved))
        self.assertEqual(
            canonical_json({"b": 1, "a": float("nan"), "c": datetime(2026, 1, 1, tzinfo=timezone.utc)}),
            '{"a":null,"b":1,"c":"2026-01-01T00:00:00Z"}',
        )
        self.assertEqual(canonical_json({10: "a", 2: "b"}), '{"10":"a","2":"b"}')
        cyc: dict[str, object] = {}
        cyc["self"] = cyc
        self.assertIsNone(canonical_json(cyc))
        self.assertEqual(
            Filter.and_(Filter.eq("a", 1), Filter.neq("b", 2)),
            {"op": "And", "children": [{"op": "Eq", "field": "a", "value": 1}, {"op": "Neq", "field": "b", "value": 2}]},
        )

    def test_canonical_get_params_elide_defaults(self) -> None:
        qp = try_query_get_params({"limit": 50, "offset": 0, "includeTotal": True, "where": {"op": "Eq", "field": "a", "value": 1}})
        self.assertEqual(qp, {"where": '{"field":"a","op":"Eq","value":1}'})
        sp = try_search_get_params({"query": "hi", "limit": 20, "offset": 0, "includeTotal": True})
        self.assertEqual(sp, {"q": "hi"})
        self.assertEqual(try_count_get_params(None), {})
        self.assertIsNotNone(try_query_get_params({"where": {"op": "Eq", "field": "a", "value": "é" * 300}}))
        big = "é" * 350
        self.assertIsNone(try_query_get_params({"where": {"op": "Eq", "field": "a", "value": big}}))
        self.assertEqual(
            try_query_get_params({"where": {"op": "Eq", "field": "a", "value": math.inf}}),
            {"where": '{"field":"a","op":"Eq","value":null}'},
        )


class LiveDecoderTest(unittest.TestCase):
    def test_byte_decoder_matches_line_decoder(self) -> None:
        doc = {"id": "d1", "createdAt": "t1", "updatedAt": "t2", "data": {"n": 1}}
        payload = json.dumps({"q": {"watch": {"reset": True, "total": 1, "put": [doc]}}})
        raw = f": keepalive\r\nevent: live\r\ndata: {payload}\r\n\r\nevent: shutdown\r\nretry: 500\r\n\r\n".encode("utf-8")
        byte_dec = _SseByteDecoder()
        events = []
        for idx in range(0, len(raw), 7):
            events.extend(byte_dec.feed(raw[idx : idx + 7]))
        self.assertEqual(len(events), 2)
        snap = _handle_bytes(*events[0])
        rec = _handle_bytes(*events[1])
        self.assertIsInstance(rec, _Reconnect)
        self.assertEqual(rec.delay_seconds, 0.5)
        line_dec = _SseDecoder()
        line_snap = None
        for line in raw.decode("utf-8").splitlines():
            ev = line_dec.feed(line)
            if ev is not None and ev.event == "live":
                line_snap = _handle(ev)
        self.assertEqual(snap, line_snap)

    def test_watch_reuses_unchanged_snapshot(self) -> None:
        doc = {"id": "d1", "createdAt": "t1", "updatedAt": "t2", "data": {"n": 1}}
        payload = json.dumps({"q": {"watch": {"reset": True, "total": 1, "put": [doc]}}})
        frame = f"event: live\ndata: {payload}\n\n".encode("utf-8")

        class _Stream(httpx.SyncByteStream):
            def __iter__(self):
                yield frame
                yield frame

        def handler(request: httpx.Request) -> httpx.Response:
            return httpx.Response(200, headers={"content-type": "text/event-stream"}, stream=_Stream())

        with httpx.Client(transport=httpx.MockTransport(handler)) as hc, TerraScaleClient("https://example.test", token="tok", http_client=hc) as client:
            with client.db("main").collection("items").query().watch() as watch:
                first = next(watch)
                self.assertIs(first, next(watch))


class ModelsErrorsTransportTest(unittest.TestCase):
    def test_models_and_errors_use_slots(self) -> None:
        doc = StoredDocument.from_dict({"id": "1", "createdAt": "a", "updatedAt": "b", "data": {"k": "v"}})
        self.assertFalse(hasattr(doc, "__dict__"))
        self.assertFalse(hasattr(ReadCacheInfo(), "__dict__"))
        resp = QueryResponse.from_dict({"items": [{"id": "1", "createdAt": "a", "updatedAt": "b", "data": {"k": "v"}}], "total": 1, "limit": 10, "offset": 0})
        self.assertEqual(len(resp.items), 1)
        err = TerraScaleError("http", "not_found", "missing", status=404)
        self.assertEqual(err.category, "not_found")
        self.assertFalse(err.retryable)
        self.assertEqual(fallback_code(404), "not_found")
        self.assertEqual(parse_retry_after(" 12 "), 12.0)
        self.assertIsNone(parse_retry_after(" "))

    def test_transport_auth_and_headers(self) -> None:
        t = SyncTransport(TransportConfig(base_url="https://api.example.test", token="secret"))
        try:
            call1 = t.state.prepare("GET", "/databases/main/collections/users/documents/1")
            _, h1, _, _ = t.state.resolve_attempt_target(call1, edge_token_failed=False, pin_fallback=False)
            call2 = t.state.prepare("GET", "/databases/main/collections/users/documents/2")
            _, h2, _, _ = t.state.resolve_attempt_target(call2, edge_token_failed=False, pin_fallback=False)
            self.assertEqual(h1["authorization"], "Bearer secret")
            self.assertIs(h1, h2)
            stream_call = t.state.prepare_stream("/databases/main/live", {"snapshots": True}, None)
            self.assertEqual(stream_call.headers["accept"], "text/event-stream")
            self.assertEqual(h1["accept"], "application/json")
            t.state.set_token("rotated")
            call3 = t.state.prepare("GET", "/databases/main/collections/users/documents/3")
            _, h3, _, _ = t.state.resolve_attempt_target(call3, edge_token_failed=False, pin_fallback=False)
            self.assertEqual(h3["authorization"], "Bearer rotated")
            t.state.set_token("")
            with self.assertRaises(TerraScaleError) as caught:
                t.state.resolve_attempt_target(call3, edge_token_failed=False, pin_fallback=False)
            self.assertEqual(caught.exception.code, "empty_token")
            custom = t.state.prepare("GET", "/databases/main/collections/users/documents/4", options=RequestOptions(headers={"Authorization": "Bearer custom"}))
            _, hc, _, _ = t.state.resolve_attempt_target(custom, edge_token_failed=False, pin_fallback=False)
            self.assertEqual(hc["authorization"], "Bearer custom")
        finally:
            t.close()

    def test_async_client_headers_and_etag(self) -> None:
        calls = 0

        def handler(request: httpx.Request) -> httpx.Response:
            nonlocal calls
            calls += 1
            if calls == 1:
                return httpx.Response(
                    200,
                    json={"id": "a", "createdAt": "t1", "updatedAt": "t2", "data": {"n": 1}},
                    headers={"etag": '"e1"', BOOKMARK_HEADER: "n1:1:10", REGIONS_HEADER: "iad", READ_TOKEN_HEADER: ""},
                )
            self.assertEqual(request.headers.get(BOOKMARK_HEADER), "n1:1:10")
            return httpx.Response(200, json={"id": "a", "createdAt": "t1", "updatedAt": "t2", "data": {"n": 2}})

        async def run() -> None:
            async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as hc, AsyncTerraScaleClient("https://api.example.test", token="t", http_client=hc) as client:
                col = client.db("main").collection("items")
                d1 = await col.get("a")
                d2 = await col.get("a")
                self.assertEqual((d1.data["n"], d2.data["n"]), (1, 2))
                self.assertEqual(client.bookmark, "n1:1:10")

        asyncio.run(run())


if __name__ == "__main__":
    unittest.main()
