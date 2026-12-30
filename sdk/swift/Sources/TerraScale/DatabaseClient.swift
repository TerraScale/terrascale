import Foundation

public struct DatabaseClient: Sendable {
    let transport: TerraScaleTransport
    public let projectId: String?
    public let name: String

    init(transport: TerraScaleTransport, projectId: String?, name: String) {
        self.transport = transport
        self.projectId = projectId
        self.name = name
    }

    public var projectInferred: Bool {
        projectId == nil || projectId?.isEmpty == true
    }

    public func runTransaction(
        _ operations: [[String: JSONValue]],
        returnDocuments: Bool = true,
        options: RequestOptions? = nil
    ) async throws -> [String: JSONValue] {
        var body: [String: JSONValue] = ["operations": .array(operations.map(JSONValue.object))]
        if !returnDocuments { body["returnDocuments"] = .bool(false) }
        return try await transport.sendJSON(
            method: "POST",
            path: try buildScopedPath(projectId: projectId, segments: ["databases", name, "transactions"]),
            bodyData: try JSONEncoder().encode(body),
            idempotent: false,
            options: options,
            as: [String: JSONValue].self
        )
    }

    public func collection(_ name: String) -> CollectionHandle<[String: JSONValue]> {
        CollectionHandle<[String: JSONValue]>(
            transport: transport,
            projectId: projectId,
            database: self.name,
            name: name
        )
    }

    public func collection<T: Codable & Sendable>(_ name: String, as type: T.Type) -> CollectionHandle<T> {
        CollectionHandle<T>(
            transport: transport,
            projectId: projectId,
            database: self.name,
            name: name
        )
    }

    public func queue(_ name: String, autoBatch: Bool = true) -> QueueHandle<JSONValue> {
        QueueHandle<JSONValue>(
            transport: transport,
            projectId: projectId,
            database: self.name,
            name: name,
            autoBatch: autoBatch
        )
    }

    public func queue<T: Codable & Sendable>(_ name: String, as type: T.Type, autoBatch: Bool = true) -> QueueHandle<T> {
        QueueHandle<T>(
            transport: transport,
            projectId: projectId,
            database: self.name,
            name: name,
            autoBatch: autoBatch
        )
    }

    public func exportQueues(options: RequestOptions? = nil) async throws -> Data {
        let path = try buildScopedPath(projectId: projectId, segments: ["databases", name, "export", "queues"])
        return try await transport.sendJSON(method: "GET", path: path, options: options, rawResponse: { $0 })
    }

    public func importQueues(_ ndjson: Data, options: RequestOptions? = nil) async throws -> QueueImportResult {
        let path = try buildScopedPath(projectId: projectId, segments: ["databases", name, "queues", "import"])
        return try await transport.sendJSON(method: "POST", path: path, bodyData: ndjson, options: options)
    }

    public func listQueues(options: QueueListOptions? = nil) async throws -> QueueListResponse {
        try await listQueuesRequest(
            transport: transport,
            projectId: projectId,
            database: self.name,
            options: options
        )
    }

    public func connectChannels(options: ChannelSocketOptions = ChannelSocketOptions()) async throws -> ChannelSocket {
        try await ChannelSocket.connect(
            transport: transport,
            projectId: projectId,
            database: self.name,
            options: options
        )
    }

    public func transaction(
        _ operations: [TransactionOperation],
        returnDocuments: Bool = true,
        options: RequestOptions? = nil
    ) async throws -> TransactionResponse {
        try await sendTransaction(
            transport: transport,
            projectId: projectId,
            database: self.name,
            operations: operations,
            returnDocuments: returnDocuments,
            options: options
        )
    }
}
