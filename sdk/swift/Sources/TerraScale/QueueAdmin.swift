import Foundation

func listQueuesRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    options: QueueListOptions?
) async throws -> QueueListResponse {
    try requireQueueIntInRange("limit", options?.limit, min: 1, max: terraScaleMaxQueueReceive)
    var query: [(String, String)] = []
    if let limit = options?.limit {
        query.append(("limit", String(limit)))
    }
    if let cursor = options?.cursor, !cursor.isEmpty {
        query.append(("cursor", cursor))
    }
    let path = try buildScopedPath(projectId: projectId, segments: ["databases", database, "queues"])
    return try await transport.sendJSON(
        method: "GET",
        path: path,
        query: query,
        options: options?.request,
        as: QueueListResponse.self
    )
}

func listProjectQueuesRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    options: ProjectQueueListOptions?
) async throws -> ProjectQueuesResponse {
    try requireQueueIntInRange("limit", options?.limit, min: 1, max: terraScaleMaxQueueReceive)
    var query: [(String, String)] = []
    if let limit = options?.limit {
        query.append(("limit", String(limit)))
    }
    if let cursor = options?.cursor, !cursor.isEmpty {
        query.append(("cursor", cursor))
    }
    if let database = options?.database, !database.isEmpty {
        query.append(("database", database))
    }
    if let search = options?.search, !search.isEmpty {
        query.append(("search", search))
    }
    if let sort = options?.sort {
        query.append(("sort", sort.rawValue))
    }
    let path = try buildScopedPath(projectId: projectId, segments: ["queues"])
    return try await transport.sendJSON(
        method: "GET",
        path: path,
        query: query,
        options: options?.request,
        as: ProjectQueuesResponse.self
    )
}

func getProjectQueueMetricsRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    range: String,
    database: String?,
    options: RequestOptions?
) async throws -> ProjectQueueMetricsResponse {
    guard !range.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
        throw queueInvalid("range must not be empty.")
    }
    var query: [(String, String)] = [("range", range)]
    if let database, !database.isEmpty {
        query.append(("database", database))
    }
    let path = try buildScopedPath(projectId: projectId, segments: ["queue-metrics"])
    return try await transport.sendJSON(
        method: "GET",
        path: path,
        query: query,
        options: options,
        as: ProjectQueueMetricsResponse.self
    )
}

private struct TransactionPayload: Encodable {
    let operations: [TransactionOperation]
    let returnDocuments: Bool
}

func executeTransactionRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    operations: [TransactionOperation],
    returnDocuments: Bool,
    options: RequestOptions?
) async throws -> TransactionResponse {
    guard !operations.isEmpty else {
        throw queueInvalid("Transaction operations must not be empty.")
    }
    let bodyData = try sharedJSONCodec.encode(
        TransactionPayload(operations: operations, returnDocuments: returnDocuments)
    )
    let path = try buildScopedPath(projectId: projectId, segments: ["databases", database, "transactions"])
    return try await transport.sendJSON(
        method: "POST",
        path: path,
        bodyData: bodyData,
        idempotent: false,
        options: options,
        as: TransactionResponse.self
    )
}

final class SharedJSONCodec: @unchecked Sendable {
    private let lock = NSLock()
    private let encoder = JSONEncoder()
    private let decoder = JSONDecoder()

    func encode<T: Encodable>(_ value: T) throws -> Data {
        lock.lock()
        defer { lock.unlock() }
        return try encoder.encode(value)
    }

    func decode<T: Decodable>(_ type: T.Type, from data: Data) throws -> T {
        lock.lock()
        defer { lock.unlock() }
        return try decoder.decode(type, from: data)
    }
}

let sharedJSONCodec = SharedJSONCodec()

final class SharedISO8601Codec: @unchecked Sendable {
    private let lock = NSLock()
    private let fractional: ISO8601DateFormatter
    private let plain: ISO8601DateFormatter

    init() {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        fractional = f
        let p = ISO8601DateFormatter()
        p.formatOptions = [.withInternetDateTime]
        plain = p
    }

    func parse(_ raw: String) -> Date? {
        lock.lock()
        defer { lock.unlock() }
        return fractional.date(from: raw) ?? plain.date(from: raw)
    }

    func format(_ date: Date) -> String {
        lock.lock()
        defer { lock.unlock() }
        return fractional.string(from: date)
    }
}

let sharedISO8601 = SharedISO8601Codec()
