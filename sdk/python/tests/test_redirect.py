from __future__ import annotations

import asyncio
import inspect
import threading
import unittest
from collections.abc import Callable
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any

import httpx

from terrascale import AsyncTerraScaleClient, TerraScaleClient, TerraScaleError

DOCUMENT = b'{"id":"a","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"n":1},"deleted":true}'

WRITES: dict[str, Callable[[Any], Any]] = {
    "insert": lambda things: things.insert({"n": 1}),
    "update": lambda things: things.update("a", {"n": 1}),
    "upsert": lambda things: things.upsert("a", {"n": 1}),
    "delete": lambda things: things.delete("a"),
    "bulk insert": lambda things: things.bulk_insert([{"n": 1}]),
    "bulk update": lambda things: things.bulk_update({"op": "eq", "field": "n", "value": 1}, {"n": 2}),
    "bulk delete": lambda things: things.bulk_delete({"op": "eq", "field": "n", "value": 1}),
    "drop": lambda things: things.drop(),
}


class RedirectTest(unittest.TestCase):
    def serve(self, status: int, address: str | None = None) -> tuple[int, list[str]]:
        arrivals: list[str] = []

        class Handler(BaseHTTPRequestHandler):
            def answer(self) -> None:
                self.rfile.read(int(self.headers.get("content-length", "0")))
                arrivals.append(f"{self.command} {self.headers.get('authorization')}")
                self.send_response(status)
                if address is not None:
                    self.send_header("location", address + self.path)
                self.send_header("content-type", "application/json")
                self.send_header("content-length", "0" if address else str(len(DOCUMENT)))
                self.end_headers()
                if address is None:
                    self.wfile.write(DOCUMENT)

            do_GET = do_POST = do_PUT = do_PATCH = do_DELETE = answer

            def log_message(self, format: str, *args: Any) -> None:
                return

        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=server.serve_forever, args=(0.01,), daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        return server.server_port, arrivals

    async def check(self, things: Any, status: int, address: str, arrivals: list[str]) -> None:
        for name, write in WRITES.items():
            with self.subTest(status=status, write=name):
                with self.assertRaises(TerraScaleError) as caught:
                    outcome = write(things)
                    if inspect.isawaitable(outcome):
                        await outcome
                error = caught.exception
                self.assertEqual((error.code, error.status, error.outcome_unknown), ("redirected", status, False))
                self.assertEqual(error.message, f"This address redirects to {address}. Use that as the base URL.")
        self.assertEqual(arrivals, [])

    def test_writes_do_not_follow_redirects(self) -> None:
        port, arrivals = self.serve(200)
        address = f"http://localhost:{port}"

        async def run(status: int) -> None:
            source, _ = self.serve(status, address)
            url = f"http://127.0.0.1:{source}"
            for follow in (False, True):
                with httpx.Client(follow_redirects=follow) as sender, TerraScaleClient(url, token="secret", http_client=sender) as client:
                    things = client.db("main").collection("things")
                    await self.check(things, status, address, arrivals)
                    if follow:
                        self.assertEqual(things.get("a").id, "a")
                        self.assertEqual(arrivals, ["GET None"])
                        arrivals.clear()
                async with (
                    httpx.AsyncClient(follow_redirects=follow) as sender,
                    AsyncTerraScaleClient(url, token="secret", http_client=sender) as client,
                ):
                    await self.check(client.db("main").collection("things"), status, address, arrivals)

        for status in (301, 302, 303, 307, 308):
            asyncio.run(run(status))


if __name__ == "__main__":
    unittest.main()
