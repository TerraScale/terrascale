import Foundation

private let receiveTimeoutMarginSeconds: TimeInterval = 10

public struct QueueMessage<T: Codable & Sendable>: Sendable {
    private let queue: QueueHandle<T>
    public let id: String
    public let lease: String
    public let body: T
    public let group: String?
    public let tenant: String?
    public let attempt: Int
    public let enqueuedAt: String
    public let expiresAt: String

    init(
        queue: QueueHandle<T>,
        id: String,
        lease: String,
        body: T,
        group: String?,
        tenant: String?,
        attempt: Int,
        enqueuedAt: String,
        expiresAt: String
    ) {
        self.queue = queue
        self.id = id
        self.lease = lease
        self.body = body
        self.group = group
        self.tenant = tenant
        self.attempt = attempt
        self.enqueuedAt = enqueuedAt
        self.expiresAt = expiresAt
    }

    public var ref: QueueLeaseRef {
        QueueLeaseRef(id: id, lease: lease)
    }

    public func ack(options: RequestOptions? = nil) async throws -> QueueMutation {
        try await queue.ack(id: id, lease: lease, options: options)
    }

    public func retry(options: QueueRetryOptions? = nil) async throws -> QueueMutation {
        try await queue.retry(id: id, lease: lease, options: options)
    }

    public func extend(options: QueueExtendOptions? = nil) async throws -> QueueMutation {
        try await queue.extend(id: id, lease: lease, options: options)
    }
}

public struct QueueExchange<T: Codable & Sendable>: Sendable {
    public let messages: [QueueMessage<T>]
    public let acknowledged: Int
    public let lost: [String]
}

private struct QueueReplaySinglePayload: Encodable {
    let id: String
}

private struct QueueReplayBatchPayload: Encodable {
    let ids: [String]
}

private struct QueueReplayAllPayload: Encodable {
    let all: Bool
}

private struct QueuePurgePayload: Encodable {
    let state: String
    var olderThanSeconds: Int?
    var limit: Int?
}

final class PrebuiltQueuePaths: Sendable {
    let base: String
    let send: String
    let batch: String
    let receive: String
    let ack: String
    let ackBatch: String
    let retry: String
    let extend: String
    let messages: String
    let replay: String
    let purge: String
    let metrics: String
    let errors: String

    init(_ base: String) {
        self.base = base
        self.send = "\(base)/send"
        self.batch = "\(base)/batch"
        self.receive = "\(base)/receive"
        self.ack = "\(base)/ack"
        self.ackBatch = "\(base)/ack/batch"
        self.retry = "\(base)/retry"
        self.extend = "\(base)/extend"
        self.messages = "\(base)/messages"
        self.replay = "\(base)/replay"
        self.purge = "\(base)/purge"
        self.metrics = "\(base)/metrics"
        self.errors = "\(base)/errors"
    }
}

public struct QueueHandle<T: Codable & Sendable>: Sendable {
    let transport: TerraScaleTransport
    public let projectId: String?
    public let database: String
    public let name: String
    private let useAutoBatch: Bool
    private let prebuiltPaths: Result<PrebuiltQueuePaths, TerraScaleError>

    init(
        transport: TerraScaleTransport,
        projectId: String?,
        database: String,
        name: String,
        autoBatch: Bool = true
    ) {
        self.transport = transport
        self.projectId = projectId
        self.database = database
        self.name = name
        self.useAutoBatch = transport.autoBatch && autoBatch
        do {
            try validateQueueName(name)
            let base = try buildScopedPath(projectId: projectId, segments: ["databases", database, "queues", name])
            self.prebuiltPaths = .success(PrebuiltQueuePaths(base))
        } catch let error as TerraScaleError {
            self.prebuiltPaths = .failure(error)
        } catch {
            self.prebuiltPaths = .failure(
                TerraScaleError(kind: .invalid, code: "validation_error", message: String(describing: error))
            )
        }
    }

    func paths() throws -> PrebuiltQueuePaths {
        switch prebuiltPaths {
        case let .success(paths):
            return paths
        case let .failure(error):
            throw error
        }
    }

    public func getWithDeadReasons(options: RequestOptions? = nil) async throws -> QueueStats {
        try await transport.sendJSON(
            method: "GET",
            path: try paths().base,
            query: [("deadReasons", "true")],
            options: options,
            as: QueueStats.self
        )
    }

    public func get(options: RequestOptions? = nil) async throws -> QueueStats {
        try await transport.sendJSON(
            method: "GET",
            path: try paths().base,
            options: options,
            as: QueueStats.self
        )
    }

    public func send(_ body: T, options: QueueSendOptions? = nil) async throws -> QueueSent {
        let p = try paths()
        let data = try encodeQueueSendObject(
            body: body,
            options: options
        )
        let idempotent = options?.isIdempotent ?? false
        let reqOpts = options?.request
        if useAutoBatch && !hasCustomRequestOptions(reqOpts) && data.count <= terraScaleMaxAutoBatchBytes {
            let credential = try await transport.resolveBatchCredential()
            return try await transport.queueBatchers.enqueueSend(
                transport: transport,
                queuePath: p.base,
                payloadBytes: data,
                idempotent: idempotent,
                credential: credential
            )
        }
        return try await transport.sendJSON(
            method: "POST",
            path: p.send,
            bodyData: data,
            idempotent: idempotent,
            options: reqOpts,
            as: QueueSent.self
        )
    }

    public func sendBatch(_ messages: [QueueBatchMessage<T>], options: RequestOptions? = nil) async throws -> [QueueSent] {
        guard !messages.isEmpty, messages.count <= terraScaleMaxQueueBatch else {
            throw queueInvalid("A queue batch holds 1 to \(terraScaleMaxQueueBatch) messages.")
        }
        let p = try paths()
        let (data, idempotent) = try encodeQueueBatch(messages)
        let response: QueueBatchSent = try await transport.sendJSON(
            method: "POST",
            path: p.batch,
            bodyData: data,
            idempotent: idempotent,
            options: options,
            as: QueueBatchSent.self
        )
        return response.messages
    }

    public func receive(options: QueueReceiveOptions? = nil) async throws -> [QueueMessage<T>] {
        try await ackAndReceive([], options: options).messages
    }

    public func ackAndReceive(_ messages: [QueueLeaseRef], options: QueueReceiveOptions? = nil) async throws -> QueueExchange<T> {
        guard messages.count <= terraScaleMaxQueueBatch else {
            throw queueInvalid("ackAndReceive takes at most \(terraScaleMaxQueueBatch) messages.")
        }
        let p = try paths()
        try requireQueueIntInRange("limit", options?.limit, min: 1, max: terraScaleMaxQueueReceive)
        try requireQueueIntInRange("waitMs", options?.waitMs, min: 0, max: terraScaleMaxQueueWaitMs)
        try requireQueueIntInRange(
            "visibilitySeconds",
            options?.visibilitySeconds,
            min: 1,
            max: terraScaleMaxQueueVisibilitySeconds
        )
        let bodyData = try buildReceiveBody(
            limit: options?.limit,
            waitMs: options?.waitMs,
            visibilitySeconds: options?.visibilitySeconds,
            acks: messages
        )
        let requestOptions: RequestOptions?
        if let waitMs = options?.waitMs, waitMs > 0, options?.request?.timeout == nil {
            requestOptions = RequestOptions(
                timeout: TimeInterval(waitMs) / 1000.0 + receiveTimeoutMarginSeconds,
                maxAttempts: options?.request?.maxAttempts,
                headers: options?.request?.headers
            )
        } else {
            requestOptions = options?.request
        }
        let raw: RawQueueReceiveResponse<T> = try await transport.sendJSON(
            method: "POST",
            path: p.receive,
            bodyData: bodyData,
            options: requestOptions,
            as: RawQueueReceiveResponse<T>.self
        )
        let received = raw.messages.map { item in
            QueueMessage(
                queue: self,
                id: item.id,
                lease: item.lease,
                body: item.body,
                group: item.group,
                tenant: item.tenant,
                attempt: item.attempt,
                enqueuedAt: item.enqueuedAt,
                expiresAt: item.expiresAt
            )
        }
        return QueueExchange(messages: received, acknowledged: raw.acknowledged ?? 0, lost: raw.lost ?? [])
    }

    public func ack(_ message: QueueLeaseRef, options: RequestOptions? = nil) async throws -> QueueMutation {
        try await ack(id: message.id, lease: message.lease, options: options)
    }

    public func ack(id: String, lease: String, options: RequestOptions? = nil) async throws -> QueueMutation {
        try requireLease(id: id, lease: lease)
        let p = try paths()
        let data = buildLeaseBody(id: id, lease: lease, delayMs: nil, visibilitySeconds: nil, error: nil)
        if useAutoBatch && !hasCustomRequestOptions(options) && data.count <= terraScaleMaxAutoBatchBytes {
            let credential = try await transport.resolveBatchCredential()
            return try await transport.queueBatchers.enqueueAck(
                transport: transport,
                queuePath: p.base,
                id: id,
                lease: lease,
                payloadBytes: data,
                credential: credential
            )
        }
        return try await transport.sendJSON(
            method: "POST",
            path: p.ack,
            bodyData: data,
            options: options,
            as: QueueMutation.self
        )
    }

    public func ackBatch(_ messages: [QueueLeaseRef], options: RequestOptions? = nil) async throws -> QueueAckBatchResponse {
        try await settleMany(try paths().ackBatch, messages, options)
    }

    public func release(_ messages: [QueueLeaseRef], options: RequestOptions? = nil) async throws -> QueueReleaseResponse {
        try await settleMany("\(try paths().base)/release", messages, options)
    }

    private func settleMany<R: Decodable & Sendable>(
        _ path: String,
        _ messages: [QueueLeaseRef],
        _ options: RequestOptions?
    ) async throws -> R {
        guard !messages.isEmpty, messages.count <= terraScaleMaxQueueBatch else {
            throw queueInvalid("One call takes 1 to \(terraScaleMaxQueueBatch) messages.")
        }
        var data = Data("{\"messages\":".utf8)
        data.reserveCapacity(messages.count * 80 + 16)
        try appendLeases(&data, messages)
        data.append(0x7D)
        return try await transport.sendJSON(method: "POST", path: path, bodyData: data, options: options, as: R.self)
    }

    public func retry(_ message: QueueLeaseRef, options: QueueRetryOptions? = nil) async throws -> QueueMutation {
        try await retry(id: message.id, lease: message.lease, options: options)
    }

    public func retry(id: String, lease: String, options: QueueRetryOptions? = nil) async throws -> QueueMutation {
        try requireLease(id: id, lease: lease)
        if let delayMs = options?.delayMs, delayMs < 0 {
            throw queueInvalid("delayMs must be a non-negative integer.")
        }
        if let error = options?.error, error.count > terraScaleMaxQueueErrorLength {
            throw queueInvalid("error must be at most \(terraScaleMaxQueueErrorLength) characters.")
        }
        let p = try paths()
        let data = buildLeaseBody(
            id: id,
            lease: lease,
            delayMs: options?.delayMs,
            visibilitySeconds: nil,
            error: options?.error
        )
        return try await transport.sendJSON(
            method: "POST",
            path: p.retry,
            bodyData: data,
            options: options?.request,
            as: QueueMutation.self
        )
    }

    public func extend(_ message: QueueLeaseRef, options: QueueExtendOptions? = nil) async throws -> QueueMutation {
        try await extend(id: message.id, lease: message.lease, options: options)
    }

    public func extend(id: String, lease: String, options: QueueExtendOptions? = nil) async throws -> QueueMutation {
        try requireLease(id: id, lease: lease)
        try requireQueueIntInRange(
            "visibilitySeconds",
            options?.visibilitySeconds,
            min: 1,
            max: terraScaleMaxQueueVisibilitySeconds
        )
        let p = try paths()
        let data = buildLeaseBody(
            id: id,
            lease: lease,
            delayMs: nil,
            visibilitySeconds: options?.visibilitySeconds,
            error: nil
        )
        return try await transport.sendJSON(
            method: "POST",
            path: p.extend,
            bodyData: data,
            options: options?.request,
            as: QueueMutation.self
        )
    }

    public func delete(options: QueueDeleteOptions? = nil) async throws -> QueueDeletedResponse {
        let query: [(String, String)] = options?.force == true ? [("force", "true")] : []
        return try await transport.sendJSON(
            method: "DELETE",
            path: try paths().base,
            query: query,
            idempotent: true,
            options: options?.request,
            as: QueueDeletedResponse.self
        )
    }

    public func listMessages(options: QueueBrowseOptions? = nil) async throws -> QueueMessagesResponse<T> {
        let state = options?.state ?? .ready
        try requireQueueIntInRange("limit", options?.limit, min: 1, max: terraScaleMaxQueuePage)
        var query: [(String, String)] = [("state", state.rawValue)]
        if let limit = options?.limit {
            query.append(("limit", String(limit)))
        }
        if let cursor = options?.cursor, !cursor.isEmpty {
            query.append(("cursor", cursor))
        }
        return try await transport.sendJSON(
            method: "GET",
            path: try paths().messages,
            query: query,
            options: options?.request,
            as: QueueMessagesResponse<T>.self
        )
    }

    public func getMessage(_ id: String, options: RequestOptions? = nil) async throws -> QueueMessageInfo<T> {
        guard !id.isEmpty else {
            throw queueInvalid("Message id must not be empty.")
        }
        let path = try appendPathSegment(try paths().messages, segment: id)
        return try await transport.sendJSON(
            method: "GET",
            path: path,
            options: options,
            as: QueueMessageInfo<T>.self
        )
    }

    public func replay(_ request: QueueReplayRequest, options: RequestOptions? = nil) async throws -> QueueReplayResponse {
        let data: Data
        switch request {
        case let .single(id):
            guard !id.isEmpty else {
                throw queueInvalid("Message id must not be empty.")
            }
            data = try sharedJSONCodec.encode(QueueReplaySinglePayload(id: id))
        case let .batch(ids):
            guard !ids.isEmpty, ids.count <= terraScaleMaxQueueReplayIDs else {
                throw queueInvalid("ids must contain 1 to \(terraScaleMaxQueueReplayIDs) message IDs.")
            }
            data = try sharedJSONCodec.encode(QueueReplayBatchPayload(ids: ids))
        case .all:
            data = try sharedJSONCodec.encode(QueueReplayAllPayload(all: true))
        }
        return try await transport.sendJSON(
            method: "POST",
            path: try paths().replay,
            bodyData: data,
            options: options,
            as: QueueReplayResponse.self
        )
    }

    public func purge(_ state: QueuePurgeState, options: RequestOptions? = nil) async throws -> QueuePurgeResponse {
        let data = try sharedJSONCodec.encode(QueuePurgePayload(state: state.rawValue))
        return try await transport.sendJSON(
            method: "POST",
            path: try paths().purge,
            bodyData: data,
            options: options,
            as: QueuePurgeResponse.self
        )
    }

    public func purgeDead(olderThanSeconds: Int, limit: Int? = nil, options: RequestOptions? = nil) async throws -> QueuePurgeResponse {
        try requireQueueIntInRange("olderThanSeconds", olderThanSeconds, min: 1, max: 366 * 86_400)
        try requireQueueIntInRange("limit", limit, min: 1, max: 100_000)
        let data = try sharedJSONCodec.encode(QueuePurgePayload(state: "dead", olderThanSeconds: olderThanSeconds, limit: limit))
        return try await transport.sendJSON(
            method: "POST",
            path: try paths().purge,
            bodyData: data,
            options: options,
            as: QueuePurgeResponse.self
        )
    }

    public func metrics(range: String = "24h", options: RequestOptions? = nil) async throws -> QueueMetricsResponse {
        guard !range.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw queueInvalid("range must not be empty.")
        }
        return try await transport.sendJSON(
            method: "GET",
            path: try paths().metrics,
            query: [("range", range)],
            options: options,
            as: QueueMetricsResponse.self
        )
    }

    public func errors(options: RequestOptions? = nil) async throws -> QueueErrorsResponse {
        return try await transport.sendJSON(
            method: "GET",
            path: try paths().errors,
            options: options,
            as: QueueErrorsResponse.self
        )
    }

    public func consume(
        options: QueueConsumeOptions = QueueConsumeOptions(),
        handler: @escaping @Sendable (QueueMessage<T>) async throws -> QueueDecision
    ) async throws -> QueueConsumeSummary {
        try await consumeQueue(self, options: options, handler: handler)
    }

    public func consume(
        options: QueueConsumeOptions = QueueConsumeOptions(),
        handler: @escaping @Sendable (QueueMessage<T>) async throws -> Void
    ) async throws -> QueueConsumeSummary {
        try await consumeQueue(self, options: options) { message in
            try await handler(message)
            return .ack
        }
    }
}

private func hasCustomRequestOptions(_ options: RequestOptions?) -> Bool {
    guard let options else { return false }
    if options.timeout != nil || options.maxAttempts != nil {
        return true
    }
    if let headers = options.headers, !headers.isEmpty {
        return true
    }
    return false
}

func validateQueueName(_ name: String) throws {
    guard !name.isEmpty, name.utf8.count <= terraScaleMaxQueueResourceNameLength else {
        throw queueInvalid(
            "Queue names must be 1 to \(terraScaleMaxQueueResourceNameLength) characters.",
            code: "invalid_name"
        )
    }
    for byte in name.utf8 {
        let valid = (byte >= 0x41 && byte <= 0x5A)
            || (byte >= 0x61 && byte <= 0x7A)
            || (byte >= 0x30 && byte <= 0x39)
            || byte == 0x5F
            || byte == 0x3A
            || byte == 0x2D
        if !valid {
            throw queueInvalid(
                "Invalid queue name '\(name)': use 1 to \(terraScaleMaxQueueResourceNameLength) letters, digits, '_', ':' or '-'.",
                code: "invalid_name"
            )
        }
    }
}

func encodeQueueBatch<T>(_ messages: [QueueBatchMessage<T>]) throws -> (Data, Bool) {
    var data = Data("{\"messages\":[".utf8)
    data.reserveCapacity(messages.count * 256 + 16)
    let encoder = JSONEncoder()
    var idempotent = true
    for (index, message) in messages.enumerated() {
        if index > 0 { data.append(0x2C) }
        let options = message.sendOptions
        idempotent = idempotent && options.isIdempotent
        try appendQueueSendObject(&data, body: message.body, options: options, encoder: encoder)
    }
    data.append(contentsOf: "]}".utf8)
    return (data, idempotent)
}

func encodeQueueSendObject<T: Encodable>(body: T, options: QueueSendOptions?) throws -> Data {
    var data = Data()
    try appendQueueSendObject(&data, body: body, options: options, encoder: nil)
    return data
}

private func appendQueueSendObject<T: Encodable>(
    _ data: inout Data, body: T, options: QueueSendOptions?, encoder: JSONEncoder?
) throws {
    let delayMs = options?.delayMs
    let deliverAt = options?.deliverAt
    let deduplicationId = options?.deduplicationId
    let group = options?.group
    let tenant = options?.tenant
    let bodyData: Data
    do {
        bodyData = try encoder?.encode(body) ?? sharedJSONCodec.encode(body)
    } catch {
        throw queueInvalid("Queue message body could not be encoded as JSON.", code: "invalid_document")
    }
    if bodyData.count > terraScaleMaxQueueBodyBytes {
        throw TerraScaleError(
            kind: .invalid,
            code: "payload_too_large",
            message: "Queue message body is \(bodyData.count) bytes; the limit is \(terraScaleMaxQueueBodyBytes)."
        )
    }
    if let delayMs, delayMs < 0 || delayMs > terraScaleMaxQueueDelayMs {
        throw queueInvalid("delayMs must be an integer from 0 to \(terraScaleMaxQueueDelayMs).")
    }
    if delayMs != nil, deliverAt != nil {
        throw queueInvalid("Pass delayMs or deliverAt, not both.")
    }
    var normalizedDeliverAt: String?
    if let deliverAt {
        guard let date = parseISO8601Date(deliverAt) else {
            throw queueInvalid("deliverAt must be a valid ISO-8601 timestamp.")
        }
        normalizedDeliverAt = formatISO8601(date)
    }
    if let deduplicationId, deduplicationId.isEmpty {
        throw queueInvalid("deduplicationId must not be empty.")
    }
    if let group, group.isEmpty {
        throw queueInvalid("group must not be empty.")
    }
    if let tenant, tenant.isEmpty {
        throw queueInvalid("tenant must not be empty.")
    }
    try requireQueueIntInRange("priority", options?.priority, min: 0, max: terraScaleMaxQueuePriority)
    if let expiresInMs = options?.expiresInMs, expiresInMs < 1_000 || expiresInMs > terraScaleMaxQueueExpiryMs {
        throw queueInvalid("expiresInMs must be an integer from 1000 to \(terraScaleMaxQueueExpiryMs).")
    }
    if group != nil || tenant != nil, let priority = options?.priority, priority > 0 {
        throw queueInvalid("A message with a group or tenant cannot have a priority.")
    }
    if options?.replaceDuplicate == true, deduplicationId == nil {
        throw queueInvalid("replaceDuplicate needs a deduplicationId.")
    }
    if data.isEmpty { data.reserveCapacity(bodyData.count + 48) }
    data.append(contentsOf: "{\"body\":".utf8)
    data.append(bodyData)
    if let delayMs {
        data.append(contentsOf: ",\"delayMs\":\(delayMs)".utf8)
    }
    if let normalizedDeliverAt {
        data.append(contentsOf: ",\"deliverAt\":".utf8)
        appendJSONString(&data, normalizedDeliverAt)
    }
    if let deduplicationId {
        data.append(contentsOf: ",\"deduplicationId\":".utf8)
        appendJSONString(&data, deduplicationId)
    }
    if let group {
        data.append(contentsOf: ",\"group\":".utf8)
        appendJSONString(&data, group)
    }
    if let tenant {
        data.append(contentsOf: ",\"tenant\":".utf8)
        appendJSONString(&data, tenant)
    }
    if options?.replaceDuplicate == true {
        data.append(contentsOf: ",\"onDuplicate\":\"replace\"".utf8)
    }
    if let priority = options?.priority {
        data.append(contentsOf: ",\"priority\":\(priority)".utf8)
    }
    if let expiresInMs = options?.expiresInMs {
        data.append(contentsOf: ",\"expiresInMs\":\(expiresInMs)".utf8)
    }
    data.append(0x7D)
}

private func appendLeases(_ data: inout Data, _ messages: [QueueLeaseRef]) throws {
    data.append(0x5B)
    for (index, message) in messages.enumerated() {
        try requireLease(id: message.id, lease: message.lease)
        if index > 0 {
            data.append(0x2C)
        }
        data.append(contentsOf: "{\"id\":".utf8)
        appendJSONString(&data, message.id)
        data.append(contentsOf: ",\"lease\":".utf8)
        appendJSONString(&data, message.lease)
        data.append(0x7D)
    }
    data.append(0x5D)
}

private func buildReceiveBody(limit: Int?, waitMs: Int?, visibilitySeconds: Int?, acks: [QueueLeaseRef]) throws -> Data {
    var parts: [String] = []
    if let limit {
        parts.append("\"limit\":\(limit)")
    }
    if let waitMs {
        parts.append("\"waitMs\":\(waitMs)")
    }
    if let visibilitySeconds {
        parts.append("\"visibilitySeconds\":\(visibilitySeconds)")
    }
    guard !acks.isEmpty else {
        return Data("{\(parts.joined(separator: ","))}".utf8)
    }
    parts.append("\"ack\":")
    var data = Data("{\(parts.joined(separator: ","))".utf8)
    try appendLeases(&data, acks)
    data.append(0x7D)
    return data
}

private func buildLeaseBody(
    id: String,
    lease: String,
    delayMs: Int64?,
    visibilitySeconds: Int?,
    error: String?
) -> Data {
    var data = Data("{\"id\":".utf8)
    data.reserveCapacity(id.utf8.count + lease.utf8.count + 48)
    appendJSONString(&data, id)
    data.append(contentsOf: ",\"lease\":".utf8)
    appendJSONString(&data, lease)
    if let delayMs {
        data.append(contentsOf: ",\"delayMs\":\(delayMs)".utf8)
    }
    if let visibilitySeconds {
        data.append(contentsOf: ",\"visibilitySeconds\":\(visibilitySeconds)".utf8)
    }
    if let error {
        data.append(contentsOf: ",\"error\":".utf8)
        appendJSONString(&data, error)
    }
    data.append(0x7D)
    return data
}

func appendJSONString(_ data: inout Data, _ value: String) {
    data.append(0x22)
    if value.utf8.allSatisfy({ $0 >= 0x20 && $0 != 0x22 && $0 != 0x5C }) {
        data.append(contentsOf: value.utf8)
        data.append(0x22)
        return
    }
    for byte in value.utf8 {
        switch byte {
        case 0x22:
            data.append(0x5C); data.append(0x22)
        case 0x5C:
            data.append(0x5C); data.append(0x5C)
        case 0x08:
            data.append(0x5C); data.append(0x62)
        case 0x0C:
            data.append(0x5C); data.append(0x66)
        case 0x0A:
            data.append(0x5C); data.append(0x6E)
        case 0x0D:
            data.append(0x5C); data.append(0x72)
        case 0x09:
            data.append(0x5C); data.append(0x74)
        case 0x00..<0x20:
            let hex = Array("0123456789abcdef".utf8)
            data.append(contentsOf: [0x5C, 0x75, 0x30, 0x30, hex[Int((byte >> 4) & 0x0F)], hex[Int(byte & 0x0F)]])
        default:
            data.append(byte)
        }
    }
    data.append(0x22)
}

private func requireLease(id: String, lease: String) throws {
    if id.isEmpty || lease.isEmpty {
        throw queueInvalid("A queue message id and lease are required.")
    }
}

func requireQueueIntInRange(_ name: String, _ value: Int?, min: Int, max: Int) throws {
    if let value, value < min || value > max {
        throw queueInvalid("\(name) must be an integer from \(min) to \(max).")
    }
}

func queueInvalid(_ message: String, code: String = "validation_error") -> TerraScaleError {
    TerraScaleError(kind: .invalid, code: code, message: message)
}

func parseISO8601Date(_ raw: String) -> Date? {
    sharedISO8601.parse(raw)
}

func formatISO8601(_ date: Date) -> String {
    sharedISO8601.format(date)
}
