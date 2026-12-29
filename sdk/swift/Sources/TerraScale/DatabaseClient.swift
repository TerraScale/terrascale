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

    public func queue(_ name: String) -> QueueHandle<JSONValue> {
        QueueHandle<JSONValue>(
            transport: transport,
            projectId: projectId,
            database: self.name,
            name: name
        )
    }

    public func queue<T: Codable & Sendable>(_ name: String, as type: T.Type) -> QueueHandle<T> {
        QueueHandle<T>(
            transport: transport,
            projectId: projectId,
            database: self.name,
            name: name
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
}
