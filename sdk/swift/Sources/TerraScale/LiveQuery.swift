import Foundation

public let terraScaleDefaultWatchReconnectDelay: TimeInterval = 1
public let terraScaleDefaultWatchMaxReconnectDelay: TimeInterval = 30
public let terraScaleDefaultWatchIdleTimeout: TimeInterval = 60
public let terraScaleDefaultWatchMaxEventBytes = 16 * 1024 * 1024

private let watchQueryName = "watch"

public struct QuerySnapshot<T: Codable & Sendable>: Sendable {
    public let items: [StoredDocument<T>]
    public let total: Int?

    public init(items: [StoredDocument<T>], total: Int? = nil) {
        self.items = items
        self.total = total
    }
}

extension QuerySnapshot: Equatable where T: Equatable {}

public struct WatchOptions: Sendable, Equatable {
    public let headers: [String: String]?
    public let reconnectDelay: TimeInterval
    public let maxReconnectDelay: TimeInterval
    public let maxReconnectAttempts: Int?
    public let idleTimeout: TimeInterval
    public let maxEventBytes: Int

    public init(
        headers: [String: String]? = nil,
        reconnectDelay: TimeInterval = terraScaleDefaultWatchReconnectDelay,
        maxReconnectDelay: TimeInterval = terraScaleDefaultWatchMaxReconnectDelay,
        maxReconnectAttempts: Int? = nil,
        idleTimeout: TimeInterval = terraScaleDefaultWatchIdleTimeout,
        maxEventBytes: Int = terraScaleDefaultWatchMaxEventBytes
    ) {
        self.headers = headers
        self.reconnectDelay = reconnectDelay
        self.maxReconnectDelay = maxReconnectDelay
        self.maxReconnectAttempts = maxReconnectAttempts
        self.idleTimeout = idleTimeout
        self.maxEventBytes = maxEventBytes
    }
}

func watchQueryStream<T: Codable & Sendable>(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    collection: String,
    request: QueryRequest,
    options: WatchOptions?,
    as type: T.Type = T.self
) -> AsyncThrowingStream<QuerySnapshot<T>, Error> {
    AsyncThrowingStream(QuerySnapshot<T>.self, bufferingPolicy: .bufferingNewest(1)) { continuation in
        let task = Task {
            do {
                try await runWatch(
                    transport: transport,
                    projectId: projectId,
                    database: database,
                    collection: collection,
                    request: request,
                    options: options ?? WatchOptions(),
                    emit: { continuation.yield($0) },
                    as: T.self
                )
                continuation.finish()
            } catch {
                continuation.finish(throwing: error)
            }
        }
        continuation.onTermination = { _ in
            task.cancel()
        }
    }
}

private enum WatchEnd {
    case cancelled
    case reconnect(TerraScaleError, retryAfter: TimeInterval?)
}

private func runWatch<T: Codable & Sendable>(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    collection: String,
    request: QueryRequest,
    options: WatchOptions,
    emit: @escaping @Sendable (QuerySnapshot<T>) -> Void,
    as type: T.Type
) async throws {
    let path = try buildScopedPath(projectId: projectId, segments: ["databases", database, "live"])
    let body = try encodeWatchBody(collection: collection, request: request)
    let startRevision = transport.sessionBox.revision
    var failures = 0
    while !Task.isCancelled {
        if transport.sessionBox.revision != startRevision {
            throw sessionChangedWatchError()
        }
        let end: WatchEnd
        do {
            let connection = try await transport.connectEventStream(
                path: path,
                bodyData: body,
                headers: options.headers,
                idleTimeout: options.idleTimeout,
                expectedRevision: startRevision
            )
            let unregister = transport.sessionBox.onSessionChange {
                connection.cancel()
            }
            defer {
                unregister()
                connection.cancel()
            }
            if transport.sessionBox.revision != startRevision {
                throw sessionChangedWatchError()
            }
            end = try await pumpWatch(
                connection: connection,
                transport: transport,
                startRevision: startRevision,
                maxEventBytes: options.maxEventBytes,
                onSnapshot: { snapshot in
                    failures = 0
                    emit(snapshot)
                },
                as: T.self
            )
        } catch let error as TerraScaleError {
            if transport.sessionBox.revision != startRevision {
                throw sessionChangedWatchError()
            }
            if Task.isCancelled || error.kind == .aborted {
                return
            }
            guard isReconnectable(error) else {
                throw error
            }
            end = .reconnect(error, retryAfter: error.retryAfterSeconds.map { TimeInterval($0) })
        }
        if transport.sessionBox.revision != startRevision {
            throw sessionChangedWatchError()
        }
        guard case .reconnect(let error, let retryAfter) = end else {
            return
        }
        failures += 1
        if let limit = options.maxReconnectAttempts, failures > max(0, limit) {
            throw error
        }
        let delay = reconnectDelay(failures: failures, retryAfter: retryAfter, options: options)
        let safeDelay = min(max(0, delay.isFinite ? delay : 0), 86_400)
        do {
            try await Task.sleep(nanoseconds: UInt64(safeDelay * 1_000_000_000))
        } catch {
            return
        }
    }
}

private func sessionChangedWatchError() -> TerraScaleError {
    TerraScaleError(
        kind: .aborted,
        code: "aborted",
        message: "The live query was stopped because the session token changed."
    )
}

private func pumpWatch<T: Codable & Sendable>(
    connection: EventStreamConnection,
    transport: TerraScaleTransport,
    startRevision: UInt64,
    maxEventBytes: Int,
    onSnapshot: (QuerySnapshot<T>) -> Void,
    as type: T.Type
) async throws -> WatchEnd {
    var parser = SSEParser(maxEventBytes: maxEventBytes)
    while true {
        let chunk: Data?
        do {
            chunk = try await connection.nextChunk()
        } catch let error as TerraScaleError {
            if transport.sessionBox.revision != startRevision {
                throw sessionChangedWatchError()
            }
            if Task.isCancelled || error.kind == .aborted {
                return .cancelled
            }
            if error.kind == .network || error.kind == .timeout {
                return .reconnect(error, retryAfter: nil)
            }
            throw error
        }
        if transport.sessionBox.revision != startRevision {
            throw sessionChangedWatchError()
        }
        if Task.isCancelled {
            return .cancelled
        }
        guard let chunk else {
            return .reconnect(
                TerraScaleError(kind: .network, code: "stream_ended", message: "The live stream ended."),
                retryAfter: nil
            )
        }
        for event in try parser.feed(chunk) {
            switch event.name {
            case "live":
                if let snapshot = try decodeWatchSnapshot(event.data, as: T.self) {
                    onSnapshot(snapshot)
                }
            case "error":
                let error = liveEventError(event.data)
                if error.isRetryable {
                    return .reconnect(error, retryAfter: parser.retryMs.map { TimeInterval($0) / 1000 })
                }
                throw error
            case "revoked":
                let reason = liveEventReason(event.data, fallback: "revoked")
                throw TerraScaleError(
                    kind: .http,
                    code: reason,
                    message: "The live stream was revoked (\(reason)).",
                    status: 401,
                    retryable: false
                )
            case "closed":
                let reason = liveEventReason(event.data, fallback: "closed")
                throw TerraScaleError(
                    kind: .http,
                    code: reason,
                    message: "The live stream was closed (\(reason)).",
                    status: 404,
                    retryable: false
                )
            case "shutdown":
                let reason = liveEventReason(event.data, fallback: "shutdown")
                return .reconnect(
                    TerraScaleError(
                        kind: .network,
                        code: "server_shutting_down",
                        message: "The server is shutting down (\(reason))."
                    ),
                    retryAfter: parser.retryMs.map { TimeInterval($0) / 1000 } ?? 5
                )
            default:
                continue
            }
        }
    }
}

private func isReconnectable(_ error: TerraScaleError) -> Bool {
    switch error.kind {
    case .network, .timeout:
        return error.code != "token_unavailable"
    case .http:
        return error.isRetryable
    case .aborted, .parse, .invalid:
        return false
    }
}

private func reconnectDelay(failures: Int, retryAfter: TimeInterval?, options: WatchOptions) -> TimeInterval {
    let ceiling = max(0, options.maxReconnectDelay.isFinite ? options.maxReconnectDelay : terraScaleDefaultWatchMaxReconnectDelay)
    if let retryAfter, retryAfter >= 0, retryAfter.isFinite {
        return min(retryAfter, ceiling)
    }
    let base = max(0, options.reconnectDelay.isFinite ? options.reconnectDelay : terraScaleDefaultWatchReconnectDelay)
    let exponent = Double(min(max(0, failures - 1), 16))
    let capped = min(ceiling, base * pow(2, exponent))
    return capped * Double.random(in: 0.5...1.0)
}

private func encodeWatchBody(collection: String, request: QueryRequest) throws -> Data {
    do {
        let encodedRequest = try JSONEncoder().encode(request)
        var query = try JSONDecoder().decode([String: JSONValue].self, from: encodedRequest)
        query["collection"] = .string(collection)
        let body: JSONValue = .object([
            "snapshots": .bool(true),
            "queries": .object([watchQueryName: .object(query)]),
        ])
        return try JSONEncoder().encode(body)
    } catch {
        throw TerraScaleError(
            kind: .invalid,
            code: "invalid_document",
            message: "Failed to encode live query request: \(error.localizedDescription)"
        )
    }
}

private struct LiveDeltaRejected: Error {}

private struct WatchKey: CodingKey {
    let stringValue: String
    let intValue: Int? = nil

    init(_ value: String) {
        self.stringValue = value
    }

    init?(stringValue: String) {
        self.stringValue = stringValue
    }

    init?(intValue: Int) {
        return nil
    }
}

private struct WatchFrame<T: Codable & Sendable>: Decodable {
    let snapshot: QuerySnapshot<T>?

    init(from decoder: Decoder) throws {
        let root = try decoder.container(keyedBy: WatchKey.self)
        let qKey = WatchKey("q")
        guard root.contains(qKey), try !root.decodeNil(forKey: qKey) else {
            snapshot = nil
            return
        }
        let queries = try root.nestedContainer(keyedBy: WatchKey.self, forKey: qKey)
        let watchKey = WatchKey(watchQueryName)
        guard queries.contains(watchKey), try !queries.decodeNil(forKey: watchKey) else {
            snapshot = nil
            return
        }
        let entry = try queries.nestedContainer(keyedBy: WatchKey.self, forKey: watchKey)
        guard try entry.decodeIfPresent(Bool.self, forKey: WatchKey("reset")) == true else {
            throw LiveDeltaRejected()
        }
        let items = try entry.decodeIfPresent([StoredDocument<T>].self, forKey: WatchKey("put")) ?? []
        let total = try entry.decodeIfPresent(Int.self, forKey: WatchKey("total"))
        snapshot = QuerySnapshot(items: items, total: total)
    }
}

private func decodeWatchSnapshot<T: Codable & Sendable>(_ data: String, as type: T.Type) throws -> QuerySnapshot<T>? {
    do {
        return try JSONDecoder().decode(WatchFrame<T>.self, from: Data(data.utf8)).snapshot
    } catch is LiveDeltaRejected {
        throw TerraScaleError(
            kind: .parse,
            code: "unexpected_live_delta",
            message: "The live stream sent an incremental change where a full snapshot was required."
        )
    } catch {
        throw TerraScaleError(
            kind: .parse,
            code: "invalid_json",
            message: "Failed to parse live query snapshot: \(error.localizedDescription)"
        )
    }
}

private func liveEventObject(_ data: String) -> [String: JSONValue]? {
    (try? JSONDecoder().decode(JSONValue.self, from: Data(data.utf8)))?.objectValue
}

private func liveEventReason(_ data: String, fallback: String) -> String {
    guard let reason = liveEventObject(data)?["reason"]?.stringValue, !reason.isEmpty else {
        return fallback
    }
    return reason
}

private func liveEventError(_ data: String) -> TerraScaleError {
    let object = liveEventObject(data)
    let code = object?["code"]?.stringValue.flatMap { $0.isEmpty ? nil : $0 } ?? "live_error"
    let message = object?["message"]?.stringValue.flatMap { $0.isEmpty ? nil : $0 } ?? "The live query failed."
    let retryable = object?["retryable"]?.boolValue ?? false
    return TerraScaleError(kind: .http, code: code, message: message, retryable: retryable)
}
