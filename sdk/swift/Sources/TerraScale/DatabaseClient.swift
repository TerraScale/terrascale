import Foundation

public struct DatabaseClient: Sendable {
    private let transport: TerraScaleTransport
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
        try await executeTransactionRequest(
            transport: transport,
            projectId: projectId,
            database: self.name,
            operations: operations,
            returnDocuments: returnDocuments,
            options: options
        )
    }
}
