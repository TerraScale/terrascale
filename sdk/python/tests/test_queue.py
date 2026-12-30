from __future__ import annotations

import asyncio
import json
import unittest

import httpx

from terrascale import AsyncTerraScaleClient, QueueSendItem, TerraScaleClient, TerraScaleError


class QueueBatcherTest(unittest.TestCase):
    def test_extract_send_item_prefers_non_none_camel_fallback(self) -> None:
        from terrascale.queue_models import extract_send_item

        raw = extract_send_item({"body": {"a": 1}, "deduplication_id": None, "deduplicationId": "k1", "delay_ms": None, "delayMs": 50})
        parsed = json.loads(raw)
        self.assertEqual(parsed, {"body": {"a": 1}, "delayMs": 50, "deduplicationId": "k1"})

    def test_send_is_repeated_only_when_nothing_was_stored(self) -> None:
        for code, want in (("queue_moving", 2), ("queue_owner_unavailable", 1)):
            calls: list[str] = []

            def handler(request: httpx.Request, code: str = code, calls: list[str] = calls) -> httpx.Response:
                calls.append(request.url.path)
                if len(calls) == 1:
                    return httpx.Response(503, json={"code": code, "message": "x"}, headers={"retry-after": "0"})
                return httpx.Response(200, json={"id": "m1", "duplicate": False})

            with httpx.Client(transport=httpx.MockTransport(handler)) as hc:
                with TerraScaleClient("http://127.0.0.1:9", api_key="k", project_id="p", http_client=hc) as client:
                    if want == 2:
                        client.db("d").queue("jobs").send({"n": 1})
                    else:
                        with self.assertRaises(TerraScaleError) as raised:
                            client.db("d").queue("jobs").send({"n": 1})
                        self.assertTrue(raised.exception.outcome_unknown)
            self.assertEqual(len(calls), want)

    def test_create_is_repeated_only_when_nothing_was_written(self) -> None:
        document = {"id": "a", "createdAt": "2026-01-01T00:00:00Z", "updatedAt": "2026-01-01T00:00:00Z", "data": {"n": 1}}
        for code, want in (("strong_owner_unavailable", 2), ("strong_outcome_unknown", 1)):
            calls: list[str] = []

            def handler(request: httpx.Request, code: str = code, calls: list[str] = calls) -> httpx.Response:
                calls.append(request.url.path)
                if len(calls) == 1:
                    return httpx.Response(503, json={"code": code, "message": "x"}, headers={"retry-after": "0"})
                return httpx.Response(201, json=document)

            async def create() -> None:
                async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as hc:
                    async with AsyncTerraScaleClient("http://127.0.0.1:9", api_key="k", http_client=hc) as client:
                        await client.db("d").collection("c").insert({"n": 1})

            if want == 2:
                asyncio.run(create())
            else:
                with self.assertRaises(TerraScaleError) as raised:
                    asyncio.run(create())
                self.assertTrue(raised.exception.outcome_unknown)
            self.assertEqual(len(calls), want)

    def test_metrics_errors_and_project_queue_endpoints(self) -> None:
        seen: list[str] = []

        def handler(request: httpx.Request) -> httpx.Response:
            seen.append(str(request.url))
            return httpx.Response(200, json={"projectId": "p", "database": "d", "queue": "jobs", "range": "1h", "queues": [], "groups": [], "series": [], "scanned": 0, "truncated": False})

        with httpx.Client(transport=httpx.MockTransport(handler)) as hc:
            with TerraScaleClient("http://127.0.0.1:9", api_key="k", project_id="p", http_client=hc) as client:
                q = client.db("d").queue("jobs")
                q.metrics(range="1h")
                q.errors()
                client.list_project_queues(limit=10, sort="depth")
                client.project_queue_metrics(range="24h", database="d")

        self.assertEqual(
            seen,
            [
                "http://127.0.0.1:9/projects/p/databases/d/queues/jobs/metrics?range=1h",
                "http://127.0.0.1:9/projects/p/databases/d/queues/jobs/errors",
                "http://127.0.0.1:9/projects/p/queues?limit=10&sort=depth",
                "http://127.0.0.1:9/projects/p/queue-metrics?range=24h&database=d",
            ],
        )

    def test_async_auto_batch_separates_idempotent_and_falls_back_on_413(self) -> None:
        calls: list[tuple[str, int]] = []

        async def handler(request: httpx.Request) -> httpx.Response:
            body = json.loads(request.content)
            if request.url.path.endswith("/batch"):
                msgs = body["messages"]
                calls.append(("batch", len(msgs)))
                if any(isinstance(m.get("body"), dict) and m["body"].get("bad") for m in msgs):
                    return httpx.Response(413, json={"error": {"code": "payload_too_large", "message": "too big"}})
                return httpx.Response(200, json={"messages": [{"id": f"b-{i}", "duplicate": False} for i in range(len(msgs))]})
            if request.url.path.endswith("/send"):
                calls.append(("send", 1))
                if isinstance(body.get("body"), dict) and body["body"].get("bad"):
                    return httpx.Response(413, json={"error": {"code": "payload_too_large", "message": "too big"}})
                return httpx.Response(200, json={"id": "s-1", "duplicate": False})
            return httpx.Response(200, json={})

        async def run() -> None:
            async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as hc:
                async with AsyncTerraScaleClient("http://127.0.0.1:9", api_key="k", project_id="p", http_client=hc) as client:
                    q = client.db("d").queue("jobs")
                    res = await asyncio.gather(
                        q.send({"n": 0}),
                        q.send({"bad": True}),
                        q.send({"n": 2}),
                        q.send({"n": 3}, deduplication_id="k1"),
                        q.send({"n": 4}, deduplication_id="k2"),
                        return_exceptions=True,
                    )
                    self.assertFalse(isinstance(res[0], BaseException))
                    self.assertIsInstance(res[1], TerraScaleError)
                    self.assertEqual(res[1].status, 413)
                    self.assertFalse(isinstance(res[2], BaseException))
                    self.assertFalse(isinstance(res[3], BaseException))
                    self.assertFalse(isinstance(res[4], BaseException))
                    self.assertEqual(calls[0], ("send", 1))

        asyncio.run(run())

    def test_auto_batch_off(self) -> None:
        urls: list[str] = []

        async def handler(request: httpx.Request) -> httpx.Response:
            urls.append(request.url.path.rsplit("/", 1)[-1])
            return httpx.Response(200, json={"id": "m1", "duplicate": False})

        async def run() -> None:
            async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as hc:
                async with AsyncTerraScaleClient("http://127.0.0.1:9", api_key="k", project_id="p", http_client=hc) as client:
                    q = client.db("d").queue("jobs", auto_batch=False)
                    await asyncio.gather(q.send(1), q.send(2), q.send(3))
                    self.assertEqual(urls, ["send", "send", "send"])

        asyncio.run(run())

    def test_send_batch_idempotent_camel_case(self) -> None:
        seen = []

        def handler(request: httpx.Request) -> httpx.Response:
            seen.append(json.loads(request.content))
            return httpx.Response(200, json={"messages": [{"id": "1", "duplicate": False}]})

        with httpx.Client(transport=httpx.MockTransport(handler)) as hc:
            with TerraScaleClient("http://127.0.0.1:9", api_key="k", project_id="p", http_client=hc) as client:
                q = client.db("d").queue("jobs")
                res = q.send_batch([{"body": 1, "deduplication_id": None, "deduplicationId": "x"}])
                self.assertEqual(res[0].id, "1")
                self.assertEqual(seen[0]["messages"][0]["deduplicationId"], "x")


if __name__ == "__main__":
    unittest.main()
