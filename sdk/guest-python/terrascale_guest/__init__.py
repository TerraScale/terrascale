"""Instance memory is a per-server cache that may disappear at any time. Store durable data in db."""

import json
from contextlib import contextmanager
from time import monotonic_ns

from .clients import (
    app_call,
    auth,
    crypto,
    db,
    files,
    http_fetch,
    jobs,
    log,
    queues,
    realtime,
    secrets,
    telemetry,
)
from .wire import HostError, pack, unpack


class Unauthorized(Exception):
    pass


class Request:
    def __init__(self, meta: dict, body: bytes):
        self.meta = meta
        self.body = body
        self.params: dict[str, str] = {}
        self.method = meta.get("method")
        self.path = meta.get("path", "/")
        self.user = meta.get("user")
        self.tenant = meta.get("tenant")
        self.instance = meta.get("instance")
        self.cookies = meta.get("cookies", {})
        self.headers = meta.get("headers", [])
        self.uploads = meta.get("uploads", [])
        self.fields = meta.get("fields", {})

    def header(self, name: str, default: str = "") -> str:
        return next((v for k, v in self.headers if k.lower() == name.lower()), default)

    def sign_in(self, page: str = "/") -> str:
        from urllib.parse import quote

        return self.meta.get("mount", "") + "/_auth/login?page=" + quote(page, safe="")

    def sign_out(self, page: str = "/") -> str:
        from urllib.parse import quote

        return self.meta.get("mount", "") + "/_auth/logout?page=" + quote(page, safe="")

    def require_user(self) -> dict:
        if self.user is None:
            raise Unauthorized()
        return self.user

    def json(self):
        return json.loads(self.body)

    def form(self) -> dict:
        if self.fields:
            return self.fields
        from urllib.parse import parse_qsl

        return dict(parse_qsl(self.body.decode(), keep_blank_values=True))

    def asset(self, path: str, bundle: str | None = None) -> str:
        if ".." in path or not path.strip("/"):
            raise ValueError("Use a relative asset path without '..'")
        base = (
            self.meta["sharedAssets"][bundle]
            if bundle
            else self.meta.get("mount", "") + "/assets"
        )
        return base.rstrip("/") + "/" + path.lstrip("/")


class Response:
    def __init__(
        self,
        body: str | bytes = b"",
        status: int = 200,
        content_type: str = "text/plain; charset=utf-8",
        **meta,
    ):
        self.body = body.encode() if isinstance(body, str) else body
        self.meta = {
            "status": status,
            "headers": [["Content-Type", content_type]],
            "cookies": [],
            **meta,
        }

    def cookie(self, name: str, value: str, **options):
        self.meta["cookies"].append({"name": name, "value": value, **options})
        return self

    def cache(self, seconds: int, *tags: str):
        self.meta["headers"].append(["Cache-Control", f"public, s-maxage={seconds}"])
        if tags:
            self.meta["headers"].append(["X-TS-Cache-Tags", ",".join(tags)])
        return self


def auto_update_script(request: Request, *, idle: int = 0, every: int = 0, nonce: str = "") -> str:
    from html import escape

    mount = request.meta.get("mount", "").rstrip("/")
    tag = f'<script defer src="{escape(mount)}/_ts/u.js"'
    for name, value in (("data-idle", idle), ("data-every", every), ("nonce", nonce)):
        if value:
            tag += f' {name}="{escape(str(value))}"'
    return tag + "></script>"


def html(template: str, **values) -> Response:
    from html import escape

    return Response(
        template.format(**{k: escape(str(v)) for k, v in values.items()}),
        content_type="text/html; charset=utf-8",
    )


def live(render: str = "render", **options) -> Response:
    return Response(directive={"kind": "live", "render": render, **options})


def proxy(url: str, body: bytes = b"", **options) -> Response:
    return Response(body, directive={"kind": "proxy", "url": url, **options})


def socket(*rooms: str, **options) -> Response:
    return Response(directive={"kind": "socket", "room": list(rooms), **options})


def elements(markup: str, selector: str, mode: str = "inner") -> dict:
    return {"type": "elements", "html": markup, "selector": selector, "mode": mode}


def signals(values: dict) -> dict:
    return {"type": "signals", "signals": values}


def broadcast(room: str, data: str, *, except_self: bool = False) -> dict:
    return {"type": "broadcast", "room": room, "data": data, "exceptSelf": except_self}


@contextmanager
def span(name: str):
    start = monotonic_ns()
    failed = True
    try:
        yield
        failed = False
    finally:
        try:
            us = (monotonic_ns() - start) // 1000
            telemetry.span(
                name=name, start_ago_us=us, duration_us=us,
                attributes={"error": "true"} if failed else None,
            )
        except Exception:
            pass


def _resolve(value):
    if hasattr(value, "__await__"):
        task = value.__await__()
        try:
            next(task)
        except StopIteration as done:
            return done.value
        task.close()
        raise RuntimeError(
            "Use synchronous TerraScale clients. There is no event loop."
        )
    return value


class App:
    def __init__(self):
        self.routes = []
        self.handlers = {}

    def on(self, export: str):
        def register(handler):
            self.handlers[export] = handler
            return handler

        return register

    def route(self, method: str, path: str):
        def register(handler):
            self.routes.append((method.upper(), path.split("/"), handler))
            return handler

        return register

    def get(self, path: str):
        return self.route("GET", path)

    def post(self, path: str):
        return self.route("POST", path)

    def _handle(self, request):
        parts = request.path.split("/")
        for method, pattern, handler in self.routes:
            if method != request.method or len(parts) != len(pattern):
                continue
            params = {}
            for expected, actual in zip(pattern, parts):
                if expected.startswith("{") and expected.endswith("}") and actual:
                    params[expected[1:-1]] = actual
                elif expected != actual:
                    break
            else:
                request.params = params
                return handler(request)
        return Response("not found", 404)

    def dispatch(self, name, frame):
        meta, body = unpack(frame)
        request = Request(meta, body)
        try:
            result = _resolve(
                (self._handle if name == "handle" else self.handlers[name])(request)
            )
        except Unauthorized:
            result = Response("unauthorized", 401)
        if name == "handle" and not isinstance(result, Response):
            if isinstance(result, (str, bytes)):
                result = Response(result)
            else:
                result = Response(
                    json.dumps(result, allow_nan=False), content_type="application/json"
                )
        if isinstance(result, Response):
            return pack(result.meta, result.body)
        if isinstance(result, tuple):
            return pack(*result)
        return pack(result if result is not None else {})


class Field:
    def __init__(self, name: str):
        self.name = name

    def eq(self, value: object) -> dict:
        return {"field": self.name, "op": "Eq", "value": value}

    def gt(self, value: float | str) -> dict:
        return {"field": self.name, "op": "Gt", "value": value}

    def lt(self, value: float | str) -> dict:
        return {"field": self.name, "op": "Lt", "value": value}

    def one_of(self, values: list) -> dict:
        return {"field": self.name, "op": "In", "value": values}


def all_of(*filters: dict) -> dict:
    return {"op": "And", "children": list(filters)}


def any_of(*filters: dict) -> dict:
    return {"op": "Or", "children": list(filters)}


def pages(collection: str, *, cursor: str | None = None, **options):
    while True:
        page = db.query(collection=collection, cursor=cursor, **options)
        yield page
        cursor = page.get("nextCursor")
        if not cursor:
            return


__all__ = [
    "auto_update_script",
    "App",
    "Field",
    "HostError",
    "Request",
    "Response",
    "Unauthorized",
    "all_of",
    "any_of",
    "app_call",
    "auth",
    "broadcast",
    "crypto",
    "db",
    "elements",
    "files",
    "html",
    "http_fetch",
    "jobs",
    "live",
    "log",
    "pages",
    "proxy",
    "queues",
    "realtime",
    "secrets",
    "signals",
    "socket",
    "span",
    "telemetry",
]
