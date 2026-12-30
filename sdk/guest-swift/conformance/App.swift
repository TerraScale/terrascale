import FoundationEssentials

struct Note: Codable { let title: String }

func handle(_ request: Request) throws -> Response {
    var router = Router()
    router.route("GET", "/ping") { _, _ in .text("pong") }
    router.route("GET", "/hello/:name") { _, params in .text("Hello " + (try params.get("name"))) }
    router.route("GET", "/auth") { request, _ in .text(try request.requireUser().id) }
    router.route("GET", "/hash") { _, _ in
        let hash = try Crypto.hash(.init(algorithm: "sha256"), body: Data("abc".utf8))
        return .text(hash.body.map { ($0 < 16 ? "0" : "") + String($0, radix: 16) }.joined())
    }
    router.route("GET", "/session") { _, _ in
        .text(try Auth.session().user?.id ?? "anonymous")
    }
    router.route("POST", "/notes") { _, _ in
        let notes = Documents<Note>("notes")
        let note = try notes.insert(Note(title: "hello"))
        let found = try notes.get(note.id)
        let page = try notes.query(where: .eq("title", "hello"), limit: 1)
        guard let first = page.items.first, first.data.title == found?.data.title else { return .text("missing", status: 404) }
        _ = try notes.delete(note.id, expectedUpdatedAt: note.updatedAt)
        return .text(first.data.title)
    }
    router.route("POST", "/files") { _, _ in
        try Files.put(.init(bucket: "files", key: "example.txt", contentType: "text/plain"), body: Data("abc".utf8))
        let file = try Files.get(.init(bucket: "files", key: "example.txt", offset: 1, length: 2))
        try Files.delete(.init(bucket: "files", key: "example.txt"))
        return .text(String(decoding: file.body, as: UTF8.self))
    }
    router.route("POST", "/queue") { _, _ in
        try Queues.send("inbox", payload: Note(title: "hello"))
        guard let message = try Queues.receive(.init(queue: "inbox", max: 1)).messages.first else { return .text("empty", status: 404) }
        let note = try message.payload.decode(Note.self)
        try Queues.ack(.init(queue: "inbox", id: message.id, lease: message.lease))
        return .text(note.title)
    }
    router.route("POST", "/room") { _, _ in
        .text(try Realtime.publish(.init(room: "lobby", event: "hello")).delivered)
    }
    router.route("POST", "/purge") { _, _ in
        .text(try Realtime.purgeCache(.init(paths: ["/ping"])).delivered)
    }
    fullRoutes(&router)
    return try router(request)
}

private var started = ""

func onStart(_ input: Packet<OnStartInput>) -> Packet<OnStartOutput> {
    started = input.meta.instance.id
    return Packet(meta: .init())
}

func onStop(_ input: Packet<OnStopInput>) -> Packet<OnStopOutput> {
    started = ""
    return Packet(meta: .init())
}

func beforeUpload(_ request: Request) -> Response { .text("ok") }

func handleTool(_ input: Packet<HandleToolInput>) -> Packet<HandleToolOutput> {
    Packet(meta: .init(result: input.meta.payload))
}

func describeManifest(_ input: Packet<DescribeManifestInput>) throws -> Packet<DescribeManifestOutput> {
    let label = LocalizedText(en: "Notes", ptBR: "Notas")
    return try Packet(meta: .describe(
        menu: [.init(id: "notes", path: "/notes", label: label)],
        permissions: [.init(id: "read", label: label)],
        tools: [.init(name: "lookup", export: "handle_tool", description: label, input: .object(["type": .string("object")]))]))
}

func paymentQuote(_ input: Packet<PaymentQuoteInput>) -> Packet<PaymentQuoteOutput> {
    Packet(meta: .init(reference: input.meta.reference, amount: 125, currency: "usd", title: "Note"))
}

func paymentConfirm(_ input: Packet<PaymentConfirmInput>) -> Packet<PaymentConfirmOutput> {
    Packet(meta: .init(status: input.meta.receipt.isEmpty ? 400 : 200))
}

private let notes = Documents<Note>("notes")

private func record(_ id: String, _ title: String) throws -> Packet<OnJobOutput> {
    _ = try notes.upsert(id, data: Note(title: title))
    return Packet(meta: .init())
}

func onQueueMessage(_ input: Packet<OnQueueMessageInput>) throws -> Packet<OnQueueMessageOutput> {
    try record("queue", input.meta.payload.decode(String.self))
}

func onJob(_ input: Packet<OnJobInput>) throws -> Packet<OnJobOutput> {
    try record("job", input.meta.payload.decode(String.self))
}

func onCron(_ input: Packet<OnCronInput>) throws -> Packet<OnCronOutput> {
    try record("cron", input.meta.name)
}

func onWsConnect(_ request: Request) -> Response { .socket(rooms: ["notes"]) }

func onWsMessage(_ input: Packet<OnWsMessageInput>) throws -> Packet<OnWsMessageOutput> {
    let action = SocketAction(type: .broadcast, room: "notes", exceptSelf: true, data: String(decoding: input.body, as: UTF8.self))
    return try Packet(meta: .send([action]))
}

private func string(_ value: JSONValue?) throws -> String {
    guard case .string(let text) = value else { throw GuestError.invalidParameter }
    return text
}

private func fullRoutes(_ router: inout Router) {
    router.route("GET", "/cookie") { q, _ in .text(q.cookie("theme") ?? "") }
    router.route("POST", "/form") { q, _ in .text(q.form["title"] ?? "") }
    router.route("POST", "/escape") { q, _ in .text(escapeHTML(String(decoding: q.body, as: UTF8.self))) }
    router.route("GET", "/shared") { q, _ in .text(q.sharedAsset("theme", file: "theme.css") ?? "") }
    router.route("GET", "/links") { q, _ in .text(q.signIn(page: "/notes") + " " + q.signOut(page: "/notes")) }
    router.route("GET", "/cache") { _, _ in .text("cached").cached(seconds: 60) }
    router.route("GET", "/instance") { q, _ in .text(!started.isEmpty && started == q.meta.instance?.id ? "started" : "missing") }
    router.route("POST", "/upload") { q, _ in .text(q.meta.uploads.first?.fileName ?? "") }
    router.route("POST", "/cursor") { _, _ in
        let filter = try Filter.eq("title", "cursor")
        _ = try notes.bulkInsert([Note(title: "cursor"), Note(title: "cursor")])
        var count = 0
        var cursor: String?
        repeat {
            let page = try notes.query(where: filter, limit: 1, cursor: cursor)
            count += page.items.count
            cursor = page.nextCursor
        } while cursor != nil
        _ = try notes.bulkDelete(where: filter)
        return .text(String(count))
    }
    router.route("POST", "/conflict") { _, _ in
        let note = try notes.insert(Note(title: "original"))
        defer { _ = try? notes.delete(note.id) }
        do {
            for title in ["new", "stale"] {
                _ = try notes.update(note.id, patch: Note(title: title), expectedUpdatedAt: note.updatedAt)
            }
            return .text("unexpected success", status: 500)
        } catch let error as HostError { return .text(error.code) }
    }
    router.route("GET", "/live") { _, _ in
        let d = try Response.live(room: "notes").meta.directive
        return try .text(string(d?["kind"]) + ":" + string(d?["room"]))
    }
    router.route("GET", "/socket") { _, _ in
        let d = Response.socket(rooms: ["notes"]).meta.directive
        guard case .array(let rooms) = d?["room"] else { throw GuestError.invalidParameter }
        return try .text(string(d?["kind"]) + ":" + string(rooms.first))
    }
    router.route("GET", "/proxy") { _, _ in
        let d = try Response.proxy(url: "https://example.org", transform: true).meta.directive
        return try .text(string(d?["kind"]) + ":" + string(d?["transform"]))
    }
    router.route("GET", "/manifest") { _, _ in
        let d = try describeManifest(Packet(meta: .init())).meta
        let values = [d.menu?.first?["id"], d.menu?.first?["path"], d.permissions?.first?["id"], d.tools?.first?["name"]]
        return try .text(values.map(string).joined(separator: ":"))
    }
    router.route("POST", "/quote") { q, _ in
        let quote = paymentQuote(Packet(meta: .init(reference: String(decoding: q.body, as: UTF8.self), page: "/"))).meta
        return .text("\(quote.reference):\(quote.amount):\(quote.currency)")
    }
    router.route("POST", "/confirm") { q, _ in
        let input = PaymentConfirmInput(reference: "note", receipt: String(decoding: q.body, as: UTF8.self), amount: 125, currency: "usd", mode: "test", userId: "tester", page: "/", invocationId: q.meta.id)
        return .text(String(paymentConfirm(Packet(meta: input)).meta.status))
    }
    router.route("POST", "/consumer") { q, _ in
        _ = try onQueueMessage(Packet(meta: .init(queue: "events", id: q.meta.id, attempt: 1, payload: .string(String(decoding: q.body, as: UTF8.self)))))
        return try .text(notes.get("queue")?.data.title ?? "")
    }
    router.route("POST", "/job") { q, _ in
        _ = try onJob(Packet(meta: .init(id: q.meta.id, export: "on_job", attempt: 1, payload: .string(String(decoding: q.body, as: UTF8.self)), dueAt: q.meta.time)))
        return try .text(notes.get("job")?.data.title ?? "")
    }
    router.route("POST", "/cron") { q, _ in
        _ = try onCron(Packet(meta: .init(name: String(decoding: q.body, as: UTF8.self), scheduledAt: q.meta.time, attempt: 1)))
        return try .text(notes.get("cron")?.data.title ?? "")
    }
    router.route("POST", "/deliver") { _, _ in
        try Queues.send("events", payload: "delivered")
        try Jobs.schedule(.init(export: "on_job", payload: .string("scheduled"), delaySeconds: 1))
        return .text("accepted")
    }
    router.route("POST", "/timing-error") { _, _ in
        enum Probe: Error { case expected }
        do {
            return try Telemetry.span("failure") { throw Probe.expected }
        } catch Probe.expected {
            return .text("caught")
        }
    }
    router.route("POST", "/timing") { _, _ in Telemetry.span("local") { .text("timed") } }
    router.route("POST", "/host/:module/:op") { q, p in try probe(q, module: p.get("module")) }
}

private func probe(_ request: Request, module: String) throws -> Response {
    let host: (UnsafeRawPointer, Int32) -> Int32
    switch module {
    case "ts_db": host = ts_db
    case "ts_files": host = ts_files
    case "ts_queues": host = ts_queues
    case "ts_jobs": host = ts_jobs
    case "ts_auth": host = ts_auth
    case "ts_secrets": host = ts_secrets
    case "ts_http_fetch": host = ts_http_fetch
    case "ts_crypto": host = ts_crypto
    case "ts_realtime": host = ts_realtime
    case "ts_log": host = ts_log
    case "ts_app_call": host = ts_app_call
    case "ts_telemetry": host = ts_telemetry
    default: return .text("unknown module", status: 404)
    }
    let body = request.meta.headers.first { $0.first?.lowercased() == "x-probe-body" }?.last ?? ""
    do {
        let reply = try hostCall(host, request.json(JSONValue.self), Data(body.utf8), as: JSONValue.self)
        var result = reply.meta
        if module == "ts_secrets", case .object(var fields) = result, fields["value"] != nil {
            fields["value"] = .string("[redacted]")
            result = .object(fields)
        }
        return try .json(["result": result, "bytes": .integer(Int64(reply.body.count))])
    } catch let error as HostError {
        return try .json(["code": error.code, "message": error.message])
    }
}
