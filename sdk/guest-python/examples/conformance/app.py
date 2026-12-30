from terrascale_guest import (
    App,
    Field,
    HostError,
    Request,
    Response,
    auth,
    broadcast,
    crypto,
    db,
    files,
    html,
    live,
    pages,
    proxy,
    queues,
    realtime,
    socket,
    span,
)

app = App()


@app.get("/ping")
def ping(request):
    return "pong"


@app.get("/hello/{name}")
def hello(request):
    return "Hello " + request.params["name"]


@app.get("/auth")
def current_user(request):
    return request.require_user()


@app.get("/hash")
def digest(request):
    return crypto.hash(algorithm="sha256", body=b"abc")[1].hex()


@app.get("/db")
def query(request):
    return db.query(collection="notes", limit=1)["items"]


@app.get("/session")
def session(request):
    return "anonymous" if not auth.session().get("user") else "signed in"


@app.post("/notes")
def notes(request):
    db.insert(collection="notes", data={"title": "hello"})
    page = next(pages("notes", where=Field("title").eq("hello"), limit=1))
    return page["items"][0]["data"]["title"]


@app.post("/files")
def file_range(request):
    files.put(bucket="files", key="sample", body=b"abcd")
    return files.get(bucket="files", key="sample", offset=1, length=2)[1]


@app.post("/queue")
def queue(request):
    queues.send(queue="inbox", payload="hello")
    message = queues.receive(queue="inbox", max=1, lease_seconds=60)["messages"][0]
    queues.ack(queue="inbox", id=message["id"], lease=message["lease"])
    return message["payload"]


@app.post("/room")
def room(request):
    return realtime.publish(room="lobby", event="note", data="hello")["delivered"]


@app.post("/purge")
def purge(request):
    return realtime.purge_cache(tags=["notes"])["delivered"]


@app.get("/probe")
def probe(request):
    from operations import operations

    from terrascale_guest import clients

    results = []
    messages = []
    job = None
    for module, op, method, example, send_bytes, get_bytes in operations:
        operation = getattr(getattr(clients, module[3:]), method)
        args = example.copy()
        if send_bytes:
            args["body"] = b"abc"
        if op == "signXml":
            args["body"] = b'<root><note Id="note">hello</note></root>'
        if module == "ts_jobs" and op != "schedule":
            args["id"] = job
        if module == "ts_queues":
            if op == "send":
                for _ in range(3):
                    operation(**args)
            elif op != "receive" and messages:
                message = messages.pop()
                args.update(id=message["id"], lease=message["lease"])
        try:
            answer = operation(**args)
            result, data = answer if get_bytes else (answer, b"")
            if module == "ts_secrets" and isinstance(result.get("value"), str):
                result["value"] = "[redacted]"
            if module == "ts_jobs" and op == "schedule":
                job = result["id"]
            if module == "ts_queues" and op == "receive":
                messages = result["messages"].copy()
            outcome = {"result": result, "bytes": len(data)}
        except HostError as error:
            outcome = {"code": error.code}
        results.append([module, op, outcome])
    return results


@app.on("handle_tool")
def tool(request):
    return {"result": request.meta.get("payload")}


started = None


@app.on("on_start")
def start(request):
    global started
    started = request.instance["id"]


@app.on("on_stop")
def stop(request):
    global started
    started = None


@app.get("/instance")
def instance(request):
    return "started" if started and started == request.instance["id"] else "missing"


@app.get("/cookie")
def cookie(request):
    return request.cookies["theme"]


@app.post("/form")
def form(request):
    return request.form()["title"]


@app.post("/escape")
def escape(request):
    return html("{value}", value=request.body.decode())


@app.get("/shared")
def shared(request):
    return request.asset("theme.css", "theme")


@app.get("/links")
def links(request):
    return request.sign_in("/notes") + " " + request.sign_out("/notes")


@app.get("/cache")
def cache(request):
    return Response("cached").cache(60)


@app.post("/cursor")
def cursor(request):
    for _ in range(2):
        db.insert(collection="notes", data={"title": "cursor"})
    results = pages("notes", where=Field("title").eq("cursor"), limit=1)
    return sum(len(page["items"]) for page in results)


@app.post("/conflict")
def conflict(request):
    note = db.insert(collection="notes", data={"title": "first"})
    db.update(collection="notes", id=note["id"], data={"title": "second"})
    try:
        db.update(
            collection="notes",
            id=note["id"],
            data={"title": "third"},
            expected_updated_at=note["updatedAt"],
        )
    except HostError as exc:
        return exc.code
    return "unexpected success"


@app.on("before_upload")
def authorize(request):
    return Response("ok")


@app.post("/upload")
def upload(request):
    return request.uploads[0]["fileName"]


@app.get("/live")
def stream(request):
    d = live(room="notes").meta["directive"]
    return d["kind"] + ":" + d["room"]


@app.on("on_ws_connect")
def connect(request):
    return socket("notes")


@app.on("on_ws_message")
def message(request):
    return {"actions": [broadcast("notes", request.body.decode(), except_self=True)]}


@app.get("/socket")
def rooms(request):
    d = connect(request).meta["directive"]
    return d["kind"] + ":" + d["room"][0]


@app.get("/proxy")
def ai(request):
    d = proxy("https://example.invalid/", transform="transform").meta["directive"]
    return d["kind"] + ":" + d["transform"]


@app.on("describe_manifest")
def describe(request):
    label = {"pt-BR": "Notas", "en": "Notes"}
    return {
        "menu": [{"id": "notes", "path": "/notes", "label": label}],
        "permissions": [{"id": "read", "label": {"pt-BR": "Ler", "en": "Read"}}],
        "tools": [
            {
                "name": "lookup",
                "export": "handle_tool",
                "description": label,
                "input": {"type": "object"},
            }
        ],
    }


@app.get("/manifest")
def manifest(request):
    d = describe(request)
    menu = d["menu"][0]
    return ":".join(
        [menu["id"], menu["path"], d["permissions"][0]["id"], d["tools"][0]["name"]]
    )


@app.on("payment_quote")
def quote(request):
    return {
        "reference": request.meta["reference"],
        "amount": 125,
        "currency": "usd",
        "title": "Note",
    }


@app.post("/quote")
def price(request):
    result = quote(Request({"reference": request.body.decode()}, b""))
    return "{reference}:{amount}:{currency}".format(**result)


@app.on("payment_confirm")
def confirm(request):
    return {"status": 200 if request.meta["receipt"] else 400}


@app.post("/confirm")
def receipt(request):
    return str(confirm(Request({"receipt": request.body.decode()}, b""))["status"])


def record(kind: str, value: str) -> str:
    note = db.insert(collection="notes", data={"kind": kind, "value": value})
    return note["data"]["value"]


@app.on("on_queue_message")
@app.post("/consumer")
def consume(request):
    value = record(
        "queue", request.body.decode() if request.method else request.meta["payload"]
    )
    if request.method:
        return value


@app.on("on_job")
@app.post("/job")
def job(request):
    value = record(
        "job", request.body.decode() if request.method else request.meta["payload"]
    )
    if request.method:
        return value


@app.on("on_cron")
@app.post("/cron")
def cron(request):
    value = record(
        "cron", request.body.decode() if request.method else request.meta["name"]
    )
    if request.method:
        return value


@app.post("/timing-error")
def timing_error(request):
    probe = ValueError("probe")
    try:
        with span("failure"):
            raise probe
    except ValueError as error:
        if error is not probe:
            raise
        return "caught"


@app.post("/timing")
def timing(request):
    with span("timing"):
        return "timed"


@app.post("/host/{module}/{op}")
def host(request):
    from terrascale_guest.wire import call

    meta = request.json()
    module = request.params["module"]
    if meta.get("op") != request.params["op"]:
        return Response("invalid operation", 400)
    try:
        result, body = call(module, meta, request.header("X-Probe-Body").encode(), True)
    except HostError as error:
        return {"code": error.code}
    if module == "ts_secrets":
        result = {"value": "[redacted]"}
    return {"result": result, "bytes": len(body)}
