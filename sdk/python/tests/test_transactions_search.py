from __future__ import annotations

import asyncio
import inspect
import json
import unittest
from collections.abc import Callable
from datetime import datetime, timezone
from typing import Any

import httpx

from terrascale import AsyncTerraScaleClient, SearchHit, TerraScaleClient, TerraScaleError
from terrascale.transport_helpers import DirectRequests

VERSION = "2026-12-30T11:00:00.1234567+00:00"
SEARCH_PATH = "/databases/main/collections/posts/search"


def run_on_both_clients(respond: Callable[[httpx.Request], httpx.Response], use: Callable[[Any], Any]) -> list[Any]:
    async def run_async() -> Any:
        async with httpx.AsyncClient(transport=httpx.MockTransport(respond)) as http, AsyncTerraScaleClient("https://sdk.invalid", token="t", http_client=http) as client:
            result = use(client.db("main"))
            return await result if inspect.isawaitable(result) else result

    with httpx.Client(transport=httpx.MockTransport(respond)) as http, TerraScaleClient("https://sdk.invalid", token="t", http_client=http) as client:
        first = use(client.db("main"))
    return [first, asyncio.run(run_async())]


class TransactionTest(unittest.TestCase):
    def test_checks_versions_and_options_on_the_wire(self) -> None:
        bodies: list[Any] = []

        def respond(request: httpx.Request) -> httpx.Response:
            bodies.append(json.loads(request.content))
            return httpx.Response(200, json={"results": [
                {"op": "Check", "collection": "rules", "id": "tax", "document": None},
                {"op": "Update", "collection": "orders", "id": "o1", "updatedAt": VERSION},
                {"op": "Upsert", "collection": "orders", "id": "o2", "updatedAt": VERSION},
                {"op": "Delete", "collection": "orders", "id": "o3", "missing": True},
            ]})

        def use(db: Any) -> Any:
            return (
                db.begin_transaction()
                .check(db.collection("rules"), "tax", VERSION)
                .update("orders", "o1", {"total": 1}, if_updated_at=VERSION)
                .upsert("orders", "o2", {"total": 2}, if_updated_at=VERSION)
                .delete("orders", "o3", if_updated_at=VERSION, if_exists=True)
                .commit(return_documents=False)
            )

        for answer in run_on_both_clients(respond, use):
            check, update, _, delete = answer.results
            self.assertEqual((check.op, check.document, check.updated_at, check.missing), ("Check", None, None, False))
            self.assertEqual((update.updated_at, delete.missing), (VERSION, True))
        expected = {
            "operations": [
                {"op": "Check", "collection": "rules", "id": "tax", "ifUpdatedAt": VERSION},
                {"op": "Update", "collection": "orders", "id": "o1", "data": {"total": 1}, "ifUpdatedAt": VERSION},
                {"op": "Upsert", "collection": "orders", "id": "o2", "data": {"total": 2}, "ifUpdatedAt": VERSION},
                {"op": "Delete", "collection": "orders", "id": "o3", "ifExists": True, "ifUpdatedAt": VERSION},
            ],
            "returnDocuments": False,
        }
        self.assertEqual(bodies, [expected, expected])

    def test_check_refuses_missing_or_inexact_versions(self) -> None:
        with TerraScaleClient("https://sdk.invalid", token="t") as client:
            tx = client.db("main").begin_transaction()
            for document_id, version in (("", VERSION), ("tax", ""), ("tax", datetime(2026, 1, 1, tzinfo=timezone.utc))):
                with self.assertRaises(TerraScaleError) as caught:
                    tx.check("rules", document_id, version)
                self.assertEqual(caught.exception.code, "validation_error")
            self.assertEqual(tx.create("rules", {"rate": 1}).to_request(), {"operations": [{"op": "Create", "collection": "rules", "data": {"rate": 1}}]})

    def test_error_names_the_failed_operation(self) -> None:
        def respond(request: httpx.Request) -> httpx.Response:
            return httpx.Response(412, json={"code": "precondition_failed", "message": "changed", "operation": {"index": 0, "collection": "rules", "id": "tax"}})

        with httpx.Client(transport=httpx.MockTransport(respond)) as http, TerraScaleClient("https://sdk.invalid", token="t", http_client=http) as client:
            with self.assertRaises(TerraScaleError) as caught:
                client.db("main").begin_transaction().check("rules", "tax", VERSION).commit()
        operation = caught.exception.operation
        assert operation is not None
        self.assertEqual((caught.exception.status, operation.index, operation.collection, operation.id), (412, 0, "rules", "tax"))


class SearchTest(unittest.TestCase):
    def test_search_options_and_ids(self) -> None:
        requests: list[tuple[str, str, Any]] = []

        def respond(request: httpx.Request) -> httpx.Response:
            requests.append((request.method, request.url.raw_path.decode(), json.loads(request.content) if request.content else None))
            item = {"id": "a", "createdAt": VERSION, "updatedAt": VERSION, "data": {}, "score": 1.5}
            return httpx.Response(200, json={"items": [item], "total": 1, "limit": 20, "offset": 0})

        vector = {"field": "embedding", "vector": [1, 0.5]}
        documents = run_on_both_clients(respond, lambda db: db.collection("posts").search("red shoes", scores=True, match="any", languages=["pt", "en"], limit=200))
        ids = run_on_both_clients(respond, lambda db: db.collection("posts").search_ids("red shoes", match="any", limit=1000, offset=5, languages=["en"], include_total=False))
        run_on_both_clients(respond, lambda db: db.collection("posts").search_ids("red shoes", vector=vector))
        self.assertEqual([(answer.items[0].score, answer.items[0].updated_at) for answer in documents], [(1.5, VERSION)] * 2)
        self.assertEqual([answer.items for answer in ids], [[SearchHit("a", 1.5)]] * 2)
        self.assertEqual(requests[::2], requests[1::2])
        self.assertEqual(
            requests[::2],
            [
                ("GET", f"{SEARCH_PATH}?languages=pt%2Cen&limit=200&match=any&q=red+shoes&scores=true", None),
                ("GET", f"{SEARCH_PATH}?idsOnly=true&includeTotal=false&languages=en&limit=1000&match=any&offset=5&q=red+shoes", None),
                ("POST", SEARCH_PATH, {"query": "red shoes", "idsOnly": True, "vector": {"field": "embedding", "vector": [1.0, 0.5]}}),
            ],
        )

    def test_search_ids_refuses_documents_and_bad_vectors(self) -> None:
        with TerraScaleClient("https://sdk.invalid", token="t") as client:
            posts: Any = client.db("main").collection("posts")
            for option in ("select", "include"):
                with self.assertRaises(TypeError):
                    posts.search_ids("red", **{option: ["title"]})
            with self.assertRaises(TerraScaleError):
                posts.search("red", vector={"field": "embedding", "vector": []})


class DirectRequestTest(unittest.TestCase):
    def test_direct_requests_equal_the_requests_of_httpx(self) -> None:
        url = httpx.URL("https://sdk.invalid:8443/databases/main?q=a%20b")
        own = {"accept": "application/json", "authorization": "Bearer t"}
        with httpx.Client() as client:
            direct = DirectRequests(client)
            cases: list[tuple[str, dict[str, str], bytes | None, float | None]] = [
                ("GET", own, None, 30.0),
                ("GET", own, None, None),
                ("DELETE", own, None, 5.0),
                ("POST", own, None, 5.0),
                ("PATCH", {**own, "user-agent": "mine"}, b'{"n":1}', 5.0),
                ("POST", {**own, "host": "other.invalid"}, b"{}", 5.0),
            ]
            for cookie in (None, "kept"):
                if cookie is not None:
                    client.cookies.set("session", cookie)
                for method, headers, content, timeout in cases:
                    with self.subTest(method=method, headers=headers, timeout=timeout, cookie=cookie):
                        ours = direct.build(method, url, headers=headers, content=content, timeout=timeout)
                        theirs = client.build_request(method, url, headers=headers, content=content, timeout=timeout)
                        self.assertEqual(sorted(ours.headers.multi_items()), sorted(theirs.headers.multi_items()))
                        self.assertEqual((ours.url, ours.content, ours.extensions), (theirs.url, theirs.content, theirs.extensions))

    def test_joined_reads_do_not_share_documents(self) -> None:
        calls = 0

        async def respond(request: httpx.Request) -> httpx.Response:
            nonlocal calls
            calls += 1
            await asyncio.sleep(0.01)
            return httpx.Response(200, json={"id": "a", "createdAt": VERSION, "updatedAt": VERSION, "data": {"tags": []}})

        async def run() -> None:
            async with httpx.AsyncClient(transport=httpx.MockTransport(respond)) as http, AsyncTerraScaleClient("https://sdk.invalid", token="t", http_client=http) as client:
                posts = client.db("main").collection("posts")
                documents = await asyncio.gather(*(posts.get("a") for _ in range(3)))
                self.assertEqual(calls, 1)
                self.assertEqual(len({id(document.data["tags"]) for document in documents}), 3)

        asyncio.run(run())


if __name__ == "__main__":
    unittest.main()
