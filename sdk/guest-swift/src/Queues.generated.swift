import FoundationEssentials

enum Queues {}

struct QueuesSendInput: Encodable {
    let op = "send"
    var database: String?
    var queue: String
    var payload: JSONValue?
    var delaySeconds: Double?
    var dedupeKey: String?
}

struct QueuesSendResult: Decodable {
    var id: String
    var visibleAt: String?
    var deduplicated: Bool
    var state: String?
}

extension Queues {
    @discardableResult
    static func send(_ input: QueuesSendInput) throws -> QueuesSendResult {
        try hostCall(ts_queues, input, as: QueuesSendResult.self).meta
    }
}

struct QueuesReceiveInput: Encodable {
    let op = "receive"
    var database: String?
    var queue: String
    var max: Int64?
    var leaseSeconds: Double?
}

struct QueuesReceiveResultMessagesItem: Decodable {
    var id: String
    var queue: String
    var payload: JSONValue
    var attempt: Int64
    var maxAttempts: Int64
    var enqueuedAt: String
    var expiresAt: String
    var lease: String
    var key: String?
    var lastError: String?
}

struct QueuesReceiveResult: Decodable {
    var messages: [QueuesReceiveResultMessagesItem]
}

extension Queues {
    @discardableResult
    static func receive(_ input: QueuesReceiveInput) throws -> QueuesReceiveResult {
        try hostCall(ts_queues, input, as: QueuesReceiveResult.self).meta
    }
}

struct QueuesAckInput: Encodable {
    let op = "ack"
    var database: String?
    var queue: String
    var id: String
    var lease: String
}

struct QueuesAckResult: Decodable {
    var id: String
    var acked: Bool
}

extension Queues {
    @discardableResult
    static func ack(_ input: QueuesAckInput) throws -> QueuesAckResult {
        try hostCall(ts_queues, input, as: QueuesAckResult.self).meta
    }
}

struct QueuesRetryInput: Encodable {
    let op = "retry"
    var database: String?
    var queue: String
    var id: String
    var lease: String
    var delaySeconds: Double?
    var error: String?
}

struct QueuesRetryResult: Decodable {
    var id: String
    var retried: Bool
    var attempt: Int64?
    var visibleAt: String?
    var deadLettered: Bool?
    var reason: String?
    var attempts: Int64?
}

extension Queues {
    @discardableResult
    static func retry(_ input: QueuesRetryInput) throws -> QueuesRetryResult {
        try hostCall(ts_queues, input, as: QueuesRetryResult.self).meta
    }
}

struct QueuesDeadLetterInput: Encodable {
    let op = "deadLetter"
    var database: String?
    var queue: String
    var id: String
    var lease: String
    var reason: String?
}

struct QueuesDeadLetterResult: Decodable {
    var id: String
    var deadLettered: Bool
    var reason: String
    var attempts: Int64
}

extension Queues {
    @discardableResult
    static func deadLetter(_ input: QueuesDeadLetterInput) throws -> QueuesDeadLetterResult {
        try hostCall(ts_queues, input, as: QueuesDeadLetterResult.self).meta
    }
}

struct QueuesExtendInput: Encodable {
    let op = "extend"
    var database: String?
    var queue: String
    var id: String
    var lease: String
    var leaseSeconds: Double
}

struct QueuesExtendResult: Decodable {
    var id: String
    var lease: String
    var expiresAt: String
}

extension Queues {
    @discardableResult
    static func extend(_ input: QueuesExtendInput) throws -> QueuesExtendResult {
        try hostCall(ts_queues, input, as: QueuesExtendResult.self).meta
    }
}
