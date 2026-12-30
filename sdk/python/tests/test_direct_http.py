from __future__ import annotations

import asyncio
import gzip
import os
import socket
import threading
import unittest
from collections.abc import Callable
from unittest import mock

import httpx

from terrascale import AsyncTerraScaleClient, TerraScaleClient, TerraScaleError
from terrascale.direct_http import encode_request, open_connections

SENT = b'{"id":"m1","duplicate":false}'


def plain(body: bytes = SENT, *headers: bytes, status: bytes = b"200 OK") -> bytes:
    lines = [b"HTTP/1.1 " + status, b"content-type: application/json", *headers]
    if not any(line.lower().startswith((b"content-length", b"transfer-encoding", b"connection: close")) for line in headers):
        lines.append(b"content-length: %d" % len(body))
    return b"\r\n".join(lines) + b"\r\n\r\n" + body


class RawServer:
    def __init__(self, answer: Callable[[int, bytes], list[bytes] | None]) -> None:
        self._answer = answer
        self._socket = socket.create_server(("127.0.0.1", 0))
        self.url = f"http://127.0.0.1:{self._socket.getsockname()[1]}"
        self.connections = 0
        self.requests: list[bytes] = []
        threading.Thread(target=self._accept, daemon=True).start()

    def __enter__(self) -> RawServer:
        return self

    def __exit__(self, *_: object) -> None:
        self._socket.close()

    def _accept(self) -> None:
        while True:
            try:
                connection, _ = self._socket.accept()
            except OSError:
                return
            self.connections += 1
            threading.Thread(target=self._serve, args=(connection,), daemon=True).start()

    def _serve(self, connection: socket.socket) -> None:
        with connection:
            data = b""
            while True:
                while b"\r\n\r\n" not in data:
                    part = connection.recv(65536)
                    if not part:
                        return
                    data += part
                head, _, rest = data.partition(b"\r\n\r\n")
                size = next((int(line.split(b":")[1]) for line in head.lower().split(b"\r\n") if line.startswith(b"content-length")), 0)
                while len(rest) < size:
                    rest += connection.recv(65536)
                self.requests.append(head + b"\r\n\r\n" + rest[:size])
                data = rest[size:]
                parts = self._answer(len(self.requests), self.requests[-1])
                if parts is None:
                    return
                for part in parts:
                    connection.sendall(part)
                if parts and b"connection: close" in parts[0].lower():
                    return


class DirectHttpTest(unittest.TestCase):
    def send_twice(self, server: RawServer, **options: object) -> None:
        with TerraScaleClient(server.url, api_key="k", **options) as client:
            for _ in range(2):
                self.assertEqual(client.db("d").queue("q").send({"n": 1}).id, "m1")

        async def run() -> None:
            async with AsyncTerraScaleClient(server.url, api_key="k", **options) as client:
                for _ in range(2):
                    self.assertEqual((await client.db("d").queue("q").send({"n": 1})).id, "m1")

        asyncio.run(run())

    def test_every_way_to_frame_an_answer(self) -> None:
        packed = gzip.compress(SENT)
        answers: dict[str, tuple[list[bytes], int]] = {
            "content-length": ([plain()], 2),
            "byte by byte": ([bytes([byte]) for byte in plain()], 2),
            "chunked": ([plain(b"5;x=1\r\n" + SENT[:5] + b"\r\n%x\r\n" % (len(SENT) - 5) + SENT[5:] + b"\r\n0\r\nx-t: 1\r\n\r\n", b"transfer-encoding: chunked")], 2),
            "gzip": ([plain(packed, b"content-encoding: gzip", b"content-length: %d" % len(packed))], 2),
            "early hints first": ([b"HTTP/1.1 103 Early Hints\r\nlink: x\r\n\r\n", plain()], 2),
            "until the connection closes": ([plain(SENT, b"connection: close")], 4),
        }
        for name, (parts, connections) in answers.items():
            with self.subTest(name), RawServer(lambda _n, _r, parts=parts: parts) as server:
                self.send_twice(server)
                self.assertEqual((len(server.requests), server.connections), (4, connections))
                self.assertIn(b"POST /databases/d/queues/q/send HTTP/1.1\r\n", server.requests[0])
                self.assertTrue(server.requests[0].endswith(b'\r\n\r\n{"body":{"n":1}}'))

    def test_a_send_without_an_answer_is_not_repeated_and_a_read_is(self) -> None:
        for path, calls in (("send", 1), ("get", 2)):
            with self.subTest(path), RawServer(lambda n, _r: None if n == 1 else [plain()]) as server, TerraScaleClient(server.url, api_key="k") as client:
                queue = client.db("d").queue("q")
                try:
                    queue.send({"n": 1}) if path == "send" else queue.get()
                except TerraScaleError as error:
                    self.assertEqual((error.kind, error.outcome_unknown), ("network", True))
                self.assertEqual(len(server.requests), calls)

    def test_a_slow_answer_a_closed_port_and_bad_answers_are_reported(self) -> None:
        with RawServer(lambda _n, _r: []) as server:
            with TerraScaleClient(server.url, api_key="k", timeout=0.2, max_attempts=1) as client, self.assertRaises(TerraScaleError) as slow:
                client.db("d").queue("q").send(1)
            self.assertEqual(slow.exception.kind, "timeout")
        with socket.create_server(("127.0.0.1", 0)) as unused:
            nobody = f"http://127.0.0.1:{unused.getsockname()[1]}"
        with TerraScaleClient(nobody, api_key="k", max_attempts=1) as client, self.assertRaises(TerraScaleError) as closed:
            client.db("d").queue("q").send(1)
        self.assertEqual(closed.exception.kind, "network")
        for answer in (b"SSH-2.0-x\r\n\r\n", b"HTTP/1.1 200 OK\r\ncontent-length: 2\r\ncontent-length: 3\r\n\r\nabc", b"HTTP/1.1 200 OK\r\ntransfer-encoding: chunked\r\n\r\nzz\r\n"):
            with self.subTest(answer), RawServer(lambda _n, _r, answer=answer: [answer]) as server:
                with TerraScaleClient(server.url, api_key="k", timeout=2, max_attempts=1) as client, self.assertRaises(TerraScaleError):
                    client.db("d").queue("q").send(1)

    def test_a_connection_that_the_server_closed_is_not_used_again(self) -> None:
        with RawServer(lambda _n, _r: [plain()]) as server, TerraScaleClient(server.url, api_key="k") as client:
            queue = client.db("d").queue("q")
            queue.send(1)
            connections = client._transport._direct._connections
            idle = next(iter(connections.values()))._idle
            idle[0][0].shutdown(socket.SHUT_RD)
            queue.send(2)
            self.assertEqual(server.connections, 2)

    def test_headers_cannot_be_split_and_a_proxy_uses_the_usual_client(self) -> None:
        with self.assertRaises(httpx.LocalProtocolError):
            encode_request("GET", b"/", [("a", "b\r\nx: y")], None)
        url = httpx.URL("https://example.test")
        with mock.patch.dict(os.environ, {"HTTPS_PROXY": "http://127.0.0.1:1", "NO_PROXY": ""}):
            self.assertIsNone(open_connections(httpx.Client(trust_env=False), url))

    def test_a_worker_gives_back_what_it_did_not_start(self) -> None:
        released: list[int] = []

        def answer(_n: int, request: bytes) -> list[bytes]:
            head = request.split(b"\r\n", 1)[0]
            if b"/receive" in head:
                item = b'{"id":"m%d","lease":"l","body":1,"attempt":1,"enqueuedAt":"","expiresAt":""}'
                return [plain(b'{"messages":[' + b",".join(item % i for i in range(4)) + b"]}")]
            if b"/release" in head:
                released.append(request.count(b'"lease"'))
                return [plain(b'{"released":1,"lost":[]}')]
            return [plain(b'{"acknowledged":1,"lost":[]}')]

        async def run(url: str) -> None:
            async with AsyncTerraScaleClient(url, api_key="k") as client:
                stop = asyncio.Event()

                async def handler(_message: object) -> None:
                    stop.set()
                    await asyncio.sleep(0.05)

                await asyncio.wait_for(client.db("d").queue("q").consume(handler, concurrency=2, stop_event=stop), 5)

        with RawServer(answer) as server:
            asyncio.run(run(server.url))
        self.assertGreaterEqual(sum(released), 2)


if __name__ == "__main__":
    unittest.main()
