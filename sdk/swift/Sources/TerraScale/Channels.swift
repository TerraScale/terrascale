import Foundation

public let maxChannelFrameBytes = 64 * 1024

public let fatalChannelCloseReasons: Set<String> = [
    "api_key_revoked",
    "session_revoked",
    "unauthorized",
    "forbidden",
    "insufficient_scope",
    "insufficient_role",
    "project_deleted",
    "database_deleted",
    "quota_exceeded",
]

public enum ChannelSocketStatus: String, Sendable, Equatable {
    case connecting
    case open
    case reconnecting
    case closed
}

public enum ChannelEventOp: String, Sendable, Equatable {
    case subscribed
    case unsubscribed
    case broadcast
    case presence
    case error
    case unknown
}

public struct PresenceMember: Sendable, Equatable {
    public let id: String
    public let data: JSONValue

    public init(id: String, data: JSONValue = .null) {
        self.id = id
        self.data = data
    }
}

public struct ChannelEvent: Sendable, Equatable {
    public let op: ChannelEventOp
    public let channel: String
    public let event: String?
    public let data: JSONValue?
    public let code: String?
    public let message: String?
    public let retryAfterMs: Int?

    public func presence() -> [PresenceMember] {
        guard case let .array(items) = data else { return [] }
        return items.compactMap { item in
            guard case let .object(dict) = item else { return nil }
            let id: String
            if case let .string(s) = dict["id"] { id = s } else { id = "" }
            return PresenceMember(id: id, data: dict["data"] ?? .null)
        }
    }

    public func error() -> TerraScaleError? {
        guard op == .error else { return nil }
        let errCode = (code?.isEmpty == false ? code : nil) ?? "internal_error"
        let errMessage = (message?.isEmpty == false ? message : nil) ?? "Channel request failed."
        return TerraScaleError(kind: .http, code: errCode, message: errMessage)
    }

    static func parse(_ raw: String) -> ChannelEvent? {
        guard let data = raw.data(using: .utf8),
              let decoded = try? JSONDecoder().decode([String: JSONValue].self, from: data),
              case let .string(opStr) = decoded["op"] else {
            return nil
        }
        let op = ChannelEventOp(rawValue: opStr) ?? .unknown
        let channel: String
        if case let .string(c) = decoded["channel"] { channel = c } else { channel = "" }
        let eventName: String?
        if case let .string(e) = decoded["event"] { eventName = e } else { eventName = nil }
        let code: String?
        if case let .string(cd) = decoded["code"] { code = cd } else { code = nil }
        let message: String?
        if case let .string(m) = decoded["message"] { message = m } else { message = nil }
        var retryMs: Int?
        if case let .int(n) = decoded["retryAfterMs"], n > 0 { retryMs = Int(n) }
        else if case let .double(d) = decoded["retryAfterMs"], d > 0 { retryMs = Int(d) }
        return ChannelEvent(
            op: op,
            channel: channel,
            event: eventName,
            data: decoded["data"],
            code: code,
            message: message,
            retryAfterMs: retryMs
        )
    }
}

public struct ChannelSocketOptions: Sendable, Equatable {
    public var reconnect: Bool
    public var minReconnectDelayMs: Int
    public var maxReconnectDelayMs: Int
    public var maxReconnectAttempts: Int?
    public var joinTimeoutSeconds: TimeInterval

    public init(
        reconnect: Bool = true,
        minReconnectDelayMs: Int = 500,
        maxReconnectDelayMs: Int = 30_000,
        maxReconnectAttempts: Int? = nil,
        joinTimeoutSeconds: TimeInterval = 30
    ) {
        self.reconnect = reconnect
        self.minReconnectDelayMs = minReconnectDelayMs
        self.maxReconnectDelayMs = maxReconnectDelayMs
        self.maxReconnectAttempts = maxReconnectAttempts
        self.joinTimeoutSeconds = joinTimeoutSeconds
    }
}

public actor Channel {
    public nonisolated let name: String
    public nonisolated let events: AsyncStream<ChannelEvent>
    private let continuation: AsyncStream<ChannelEvent>.Continuation
    private unowned let socket: ChannelSocket
    private var members: [PresenceMember] = []
    private var tracked: JSONValue?
    private var hasTracked = false
    private var left = false
    var joinedWaiters: [CheckedContinuation<Void, Error>] = []

    init(socket: ChannelSocket, name: String) {
        self.socket = socket
        self.name = name
        var cont: AsyncStream<ChannelEvent>.Continuation!
        self.events = AsyncStream<ChannelEvent> { cont = $0 }
        self.continuation = cont
    }

    public func presence() -> [PresenceMember] { members }

    func trackedSnapshot() -> (has: Bool, value: JSONValue?) { (hasTracked, tracked) }

    public func broadcast(_ event: String, data: JSONValue = .null) async throws {
        guard !event.isEmpty else {
            throw TerraScaleError(kind: .invalid, code: "invalid_event", message: "Channel event name must not be empty.")
        }
        try await socket.sendObject(["op": .string("broadcast"), "channel": .string(name), "event": .string(event), "data": data])
    }

    public func track(_ data: JSONValue = .null) async throws {
        tracked = data
        hasTracked = true
        try await socket.sendObject(["op": .string("track"), "channel": .string(name), "data": data])
    }

    public func untrack() async throws {
        tracked = nil
        hasTracked = false
        try await socket.sendObject(["op": .string("untrack"), "channel": .string(name)])
    }

    public func leave() async {
        if left { return }
        left = true
        await socket.leaveChannel(name)
        continuation.finish()
    }

    func waitJoined() async throws {
        try await withCheckedThrowingContinuation { cont in
            joinedWaiters.append(cont)
        }
    }

    func failJoined(_ error: Error) {
        let waiters = joinedWaiters
        joinedWaiters.removeAll()
        for w in waiters { w.resume(throwing: error) }
    }

    func deliver(_ event: ChannelEvent) {
        switch event.op {
        case .subscribed:
            let waiters = joinedWaiters
            joinedWaiters.removeAll()
            for w in waiters { w.resume() }
        case .presence:
            members = event.presence()
        case .error:
            if !joinedWaiters.isEmpty, let err = event.error() {
                failJoined(err)
            }
        default:
            break
        }
        continuation.yield(event)
    }

    func finish(error: TerraScaleError?) {
        if let error {
            failJoined(error)
            continuation.yield(ChannelEvent(op: .error, channel: name, event: nil, data: nil, code: error.code, message: error.message, retryAfterMs: nil))
        }
        continuation.finish()
    }
}

public actor ChannelSocket {
    private let transport: TerraScaleTransport
    private let path: String
    private let options: ChannelSocketOptions
    private var conn: ChannelPlatformSocket?
    private var readerTask: Task<Void, Never>?
    private var channels: [String: Channel] = [:]
    private var currentStatus: ChannelSocketStatus = .connecting
    private var lastError: TerraScaleError?
    private var fatalReason: String?
    private var retryAfterMs: Int?
    private var closed = false

    private init(transport: TerraScaleTransport, path: String, options: ChannelSocketOptions) {
        self.transport = transport
        self.path = path
        self.options = options
    }

    static func connect(transport: TerraScaleTransport, projectId: String?, database: String, options: ChannelSocketOptions) async throws -> ChannelSocket {
        let path = try buildScopedPath(projectId: projectId, segments: ["databases", database, "channels", "socket"])
        let socket = ChannelSocket(transport: transport, path: path, options: options)
        try await socket.openOnce()
        return socket
    }

    public func status() -> ChannelSocketStatus { currentStatus }

    public func error() -> TerraScaleError? { lastError }

    public func join(_ name: String) async throws -> Channel {
        guard Self.isValidName(name) else {
            throw TerraScaleError(kind: .invalid, code: "invalid_channel", message: "Channel name must match ^[A-Za-z0-9_:-]{1,96}$.")
        }
        if closed {
            throw lastError ?? TerraScaleError(kind: .aborted, code: "socket_closed", message: "The channel socket is closed.")
        }
        let ch = Channel(socket: self, name: name)
        channels[name] = ch
        try await sendObject(["op": .string("subscribe"), "channel": .string(name)])
        try await ch.waitJoined()
        return ch
    }

    public func close() {
        if closed { return }
        closed = true
        currentStatus = .closed
        readerTask?.cancel()
        readerTask = nil
        conn?.close(code: 1000, reason: "closed")
        conn = nil
        let closing = Array(channels.values)
        channels.removeAll()
        let err = TerraScaleError(kind: .aborted, code: "socket_closed", message: "The channel socket is closed.")
        Task {
            for ch in closing { await ch.finish(error: err) }
        }
    }

    func sendObject(_ obj: [String: JSONValue]) async throws {
        let encoded = try JSONEncoder().encode(obj)
        guard encoded.count <= maxChannelFrameBytes else {
            throw TerraScaleError(kind: .invalid, code: "frame_too_large", message: "Channel frames are limited to 64 KiB.")
        }
        guard !closed else {
            throw lastError ?? TerraScaleError(kind: .aborted, code: "socket_closed", message: "The channel socket is closed.")
        }
        guard let active = conn else {
            throw TerraScaleError(kind: .network, code: "socket_closed", message: "The channel socket is reconnecting.")
        }
        guard let text = String(data: encoded, encoding: .utf8) else {
            throw TerraScaleError(kind: .invalid, code: "invalid_document", message: "Could not encode frame as UTF-8.")
        }
        try await active.sendText(text)
    }

    func leaveChannel(_ name: String) async {
        guard channels.removeValue(forKey: name) != nil, !closed else { return }
        try? await sendObject(["op": .string("unsubscribe"), "channel": .string(name)])
    }

    private func openOnce() async throws {
        let base = transport.baseURL.hasSuffix("/") ? String(transport.baseURL.dropLast()) : transport.baseURL
        let wsBase: String
        if base.hasPrefix("https://") { wsBase = "wss://" + base.dropFirst(8) }
        else if base.hasPrefix("http://") { wsBase = "ws://" + base.dropFirst(7) }
        else { wsBase = base }
        guard let url = URL(string: wsBase + path) else {
            throw TerraScaleError(kind: .invalid, code: "invalid_url", message: "Invalid channel WebSocket URL.")
        }
        let cred = try await transport.resolveBatchCredential()
        let authHeader = cred.token.flatMap { $0.isEmpty ? nil : "Bearer \($0)" }
        let socket = try await ChannelPlatformSocket.connect(url: url, authHeader: authHeader, session: transport.session)
        if closed {
            socket.close(code: 1000, reason: "closed")
            return
        }
        conn = socket
        currentStatus = .open
        for ch in channels.values {
            let sub = try? JSONEncoder().encode(["op": JSONValue.string("subscribe"), "channel": .string(ch.name)])
            if let sub, let text = String(data: sub, encoding: .utf8) { try? await socket.sendText(text) }
            let snap = await ch.trackedSnapshot()
            if snap.has {
                let tr = try? JSONEncoder().encode(["op": JSONValue.string("track"), "channel": .string(ch.name), "data": snap.value ?? .null])
                if let tr, let text = String(data: tr, encoding: .utf8) { try? await socket.sendText(text) }
            }
        }
        readerTask = Task { [weak self] in
            guard let self else { return }
            await self.runLoop(socket)
        }
    }

    private func runLoop(_ socket: ChannelPlatformSocket) async {
        var current = socket
        var attempt = 0
        while !Task.isCancelled {
            while !Task.isCancelled {
                let (text, closeReason) = await current.receive()
                if let text {
                    await handleText(text)
                    continue
                }
                if closed { return }
                let fatal = fatalReason ?? closeReason.flatMap { fatalChannelCloseReasons.contains($0) ? $0 : nil }
                if let fatal {
                    await fail(TerraScaleError(kind: .http, code: fatal, message: "The connection was closed: \(fatal)."))
                    return
                }
                break
            }
            if closed { return }
            if !options.reconnect {
                await fail(TerraScaleError(kind: .network, code: "socket_closed", message: "The channel socket closed."))
                return
            }
            if let maxAttempts = options.maxReconnectAttempts, attempt >= maxAttempts {
                await fail(TerraScaleError(kind: .network, code: "socket_closed", message: "Channel reconnect limit reached."))
                return
            }
            currentStatus = .reconnecting
            let hint = retryAfterMs
            retryAfterMs = nil
            let delayMs: Int
            if let hint, hint > 0 {
                delayMs = min(hint, 60_000)
            } else {
                let cap = min(options.maxReconnectDelayMs, options.minReconnectDelayMs << min(attempt, 10))
                delayMs = Int(Double(cap) * 0.25 + Double.random(in: 0...1) * Double(cap) * 0.75)
            }
            attempt += 1
            try? await Task.sleep(nanoseconds: UInt64(max(1, delayMs)) * 1_000_000)
            if closed { return }
            do {
                try await openOnce()
                return
            } catch let err as TerraScaleError {
                if err.status == 401 || err.status == 403 {
                    await fail(err)
                    return
                }
            } catch {}
            current = conn ?? current
        }
    }

    private func handleText(_ text: String) async {
        guard let event = ChannelEvent.parse(text) else { return }
        if let retry = event.retryAfterMs { retryAfterMs = retry }
        if event.op == .error && event.channel.isEmpty, let code = event.code, fatalChannelCloseReasons.contains(code) {
            fatalReason = code
        }
        if let ch = channels[event.channel] {
            await ch.deliver(event)
        }
    }

    private func fail(_ error: TerraScaleError) async {
        if closed { return }
        closed = true
        lastError = error
        currentStatus = .closed
        conn?.close(code: 1000, reason: error.code)
        conn = nil
        let closing = Array(channels.values)
        channels.removeAll()
        for ch in closing { await ch.finish(error: error) }
    }

    private static func isValidName(_ name: String) -> Bool {
        guard !name.isEmpty && name.utf8.count <= 96 else { return false }
        return name.utf8.allSatisfy { b in
            (b >= 0x41 && b <= 0x5A) || (b >= 0x61 && b <= 0x7A) || (b >= 0x30 && b <= 0x39) || b == 0x5F || b == 0x3A || b == 0x2D
        }
    }
}
