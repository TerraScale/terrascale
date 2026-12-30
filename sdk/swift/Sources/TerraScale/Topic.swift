import Foundation

public struct TopicSubscriber: Codable, Sendable, Equatable {
    public let queue: String
    public let filter: [String: JSONValue]?
}

public struct QueueTopic: Codable, Sendable, Equatable {
    public let topic: String
    public let queues: [TopicSubscriber]
}

public struct TopicDelivery: Codable, Sendable, Equatable {
    public let queue: String
    public let id: String
    public let duplicate: Bool
}

public struct TopicPublished: Codable, Sendable, Equatable {
    public let queues: [TopicDelivery]
}

private struct TopicBatchPublished: Codable, Sendable {
    let messages: [TopicPublished]
}

private struct TopicList: Codable, Sendable {
    let topics: [QueueTopic]
}

private struct TopicSubscribe: Encodable {
    let filter: [String: JSONValue]?
}

public struct TopicHandle<T: Codable & Sendable>: Sendable {
    private let transport: TerraScaleTransport
    public let projectId: String?
    public let database: String
    public let name: String

    init(transport: TerraScaleTransport, projectId: String?, database: String, name: String) {
        self.transport = transport
        self.projectId = projectId
        self.database = database
        self.name = name
    }

    public func get(options: RequestOptions? = nil) async throws -> QueueTopic {
        try await transport.sendJSON(method: "GET", path: try path(), options: options, as: QueueTopic.self)
    }

    public func publish(_ body: T, options: QueueSendOptions? = nil) async throws -> TopicPublished {
        try await transport.sendJSON(
            method: "POST",
            path: "\(try path())/publish",
            bodyData: try encodeQueueSendObject(body: body, options: options),
            idempotent: options?.isIdempotent ?? false,
            options: options?.request,
            as: TopicPublished.self
        )
    }

    public func publishBatch(_ messages: [QueueBatchMessage<T>], options: RequestOptions? = nil) async throws -> [TopicPublished] {
        guard !messages.isEmpty, messages.count <= terraScaleMaxTopicBatch else {
            throw queueInvalid("A topic batch holds 1 to \(terraScaleMaxTopicBatch) messages.")
        }
        var data = Data("{\"messages\":[".utf8)
        for (index, message) in messages.enumerated() {
            if index > 0 {
                data.append(0x2C)
            }
            data.append(try encodeQueueSendObject(body: message.body, options: message.sendOptions))
        }
        data.append(contentsOf: "]}".utf8)
        return try await transport.sendJSON(
            method: "POST",
            path: "\(try path())/batch",
            bodyData: data,
            options: options,
            as: TopicBatchPublished.self
        ).messages
    }

    public func subscribe(
        _ queue: String,
        filter: [String: JSONValue]? = nil,
        options: RequestOptions? = nil
    ) async throws -> QueueStats {
        try await transport.sendJSON(
            method: "PUT",
            path: try queuePath(queue),
            bodyData: try sharedJSONCodec.encode(TopicSubscribe(filter: filter)),
            idempotent: true,
            options: options,
            as: QueueStats.self
        )
    }

    public func unsubscribe(_ queue: String, options: RequestOptions? = nil) async throws -> QueueStats {
        try await transport.sendJSON(method: "DELETE", path: try queuePath(queue), options: options, as: QueueStats.self)
    }

    private func path() throws -> String {
        try validateQueueName(name)
        return try buildScopedPath(projectId: projectId, segments: ["databases", database, "topics", name])
    }

    private func queuePath(_ queue: String) throws -> String {
        try validateQueueName(queue)
        return "\(try path())/queues/\(queue)"
    }
}

extension DatabaseClient {
    public func topic(_ name: String) -> TopicHandle<JSONValue> {
        topic(name, as: JSONValue.self)
    }

    public func topic<T: Codable & Sendable>(_ name: String, as type: T.Type) -> TopicHandle<T> {
        TopicHandle<T>(transport: transport, projectId: projectId, database: self.name, name: name)
    }

    public func listTopics(options: RequestOptions? = nil) async throws -> [QueueTopic] {
        try await transport.sendJSON(
            method: "GET",
            path: try buildScopedPath(projectId: projectId, segments: ["databases", name, "topics"]),
            options: options,
            as: TopicList.self
        ).topics
    }
}
