import Foundation

public let terraScaleQueueCodeLeaseLost = "lease_lost"
public let terraScaleMaxQueueBodyBytes = 256 * 1024
public let terraScaleMaxQueueBatch = 250
public let terraScaleMaxQueueReceive = 100
public let terraScaleMaxQueueWaitMs = 30_000
public let terraScaleMaxQueueVisibilitySeconds = 3_600
public let terraScaleMaxQueueAttempts = 100
public let terraScaleMaxQueueDelayMs: Int64 = 7 * 86_400_000
public let terraScaleMaxQueueErrorLength = 2_000
public let terraScaleMaxQueueReplayIDs = 100
public let terraScaleMaxQueueResourceNameLength = 96
public let terraScaleDefaultQueueWaitMs = 20_000
public let terraScaleDefaultQueueVisibilitySeconds = 30

public enum QueueMessageState: String, Codable, Sendable, Equatable {
    case ready
    case delayed
    case inFlight = "in_flight"
    case dead
}

public enum QueuePurgeState: String, Codable, Sendable, Equatable {
    case ready
    case delayed
    case dead
}

public struct QueueStats: Codable, Sendable, Equatable {
    public let name: String
    public let ready: Int64
    public let delayed: Int64
    public let inFlight: Int64
    public let dead: Int64
    public let expiredLeases: Int64
    public let oldestReadyAt: String?
    public let oldestExpiredLeaseAt: String?
    public let lastReceivedAt: String?
    public let maxAttempts: Int
    public let visibilitySeconds: Int
    public let enqueued: Int64
    public let acknowledged: Int64
}

public struct QueueListResponse: Codable, Sendable, Equatable {
    public let queues: [QueueStats]
    public let nextCursor: String?
}

public struct QueueListOptions: Sendable, Equatable {
    public let limit: Int?
    public let cursor: String?
    public let request: RequestOptions?

    public init(limit: Int? = nil, cursor: String? = nil, request: RequestOptions? = nil) {
        self.limit = limit
        self.cursor = cursor
        self.request = request
    }
}

public struct QueueConfiguration: Sendable, Equatable {
    public let maxAttempts: Int?
    public let visibilitySeconds: Int?

    public init(maxAttempts: Int? = nil, visibilitySeconds: Int? = nil) {
        self.maxAttempts = maxAttempts
        self.visibilitySeconds = visibilitySeconds
    }
}

public struct QueueSendOptions: Sendable, Equatable {
    public let delayMs: Int64?
    public let deliverAt: String?
    public let deduplicationId: String?
    public let group: String?
    public let request: RequestOptions?

    public init(
        delayMs: Int64? = nil,
        deliverAt: String? = nil,
        deduplicationId: String? = nil,
        group: String? = nil,
        request: RequestOptions? = nil
    ) {
        self.delayMs = delayMs
        self.deliverAt = deliverAt
        self.deduplicationId = deduplicationId
        self.group = group
        self.request = request
    }

    public init(
        delayMs: Int64? = nil,
        deliverAt: Date,
        deduplicationId: String? = nil,
        group: String? = nil,
        request: RequestOptions? = nil
    ) {
        self.init(
            delayMs: delayMs,
            deliverAt: formatISO8601(deliverAt),
            deduplicationId: deduplicationId,
            group: group,
            request: request
        )
    }
}

public struct QueueBatchMessage<T: Codable & Sendable>: Sendable {
    public let body: T
    public let delayMs: Int64?
    public let deliverAt: String?
    public let deduplicationId: String?
    public let group: String?

    public init(
        body: T,
        delayMs: Int64? = nil,
        deliverAt: String? = nil,
        deduplicationId: String? = nil,
        group: String? = nil
    ) {
        self.body = body
        self.delayMs = delayMs
        self.deliverAt = deliverAt
        self.deduplicationId = deduplicationId
        self.group = group
    }
}

public struct QueueSent: Codable, Sendable, Equatable {
    public let id: String
    public let duplicate: Bool
}

struct QueueBatchSent: Codable, Sendable {
    let messages: [QueueSent]
}

public struct QueueReceiveOptions: Sendable, Equatable {
    public let limit: Int?
    public let waitMs: Int?
    public let visibilitySeconds: Int?
    public let request: RequestOptions?

    public init(
        limit: Int? = nil,
        waitMs: Int? = nil,
        visibilitySeconds: Int? = nil,
        request: RequestOptions? = nil
    ) {
        self.limit = limit
        self.waitMs = waitMs
        self.visibilitySeconds = visibilitySeconds
        self.request = request
    }
}

public struct QueueLeaseRef: Codable, Sendable, Equatable {
    public let id: String
    public let lease: String

    public init(id: String, lease: String) {
        self.id = id
        self.lease = lease
    }
}

public struct QueueAckBatchResponse: Codable, Sendable, Equatable {
    public let acknowledged: Int
    public let lost: [String]
}

public struct QueueMutation: Codable, Sendable, Equatable {
    public let id: String
    public let expiresAt: String?
}

public struct QueueRetryOptions: Sendable, Equatable {
    public let delayMs: Int64?
    public let error: String?
    public let request: RequestOptions?

    public init(delayMs: Int64? = nil, error: String? = nil, request: RequestOptions? = nil) {
        self.delayMs = delayMs
        self.error = error
        self.request = request
    }
}

public struct QueueExtendOptions: Sendable, Equatable {
    public let visibilitySeconds: Int?
    public let request: RequestOptions?

    public init(visibilitySeconds: Int? = nil, request: RequestOptions? = nil) {
        self.visibilitySeconds = visibilitySeconds
        self.request = request
    }
}

public struct QueueDeleteOptions: Sendable, Equatable {
    public let force: Bool
    public let request: RequestOptions?

    public init(force: Bool = false, request: RequestOptions? = nil) {
        self.force = force
        self.request = request
    }
}

public struct QueueDeletedResponse: Codable, Sendable, Equatable {
    public let name: String
    public let deleted: Bool
    public let deletedMessages: Int64
}

public struct QueueBrowseOptions: Sendable, Equatable {
    public let state: QueueMessageState
    public let limit: Int?
    public let cursor: String?
    public let request: RequestOptions?

    public init(
        state: QueueMessageState = .ready,
        limit: Int? = nil,
        cursor: String? = nil,
        request: RequestOptions? = nil
    ) {
        self.state = state
        self.limit = limit
        self.cursor = cursor
        self.request = request
    }
}

public struct QueueMessageInfo<T: Codable & Sendable>: Codable, Sendable {
    public let id: String
    public let body: T
    public let state: QueueMessageState
    public let group: String?
    public let attempt: Int
    public let enqueuedAt: String
    public let dueAt: String?
    public let expiresAt: String?
    public let lastError: String?
    public let deadReason: String?
}

public struct QueueMessagesResponse<T: Codable & Sendable>: Codable, Sendable {
    public let messages: [QueueMessageInfo<T>]
    public let nextCursor: String?
}

public enum QueueReplayRequest: Sendable, Equatable {
    case single(String)
    case batch([String])
    case all
}

public struct QueueReplayResponse: Codable, Sendable, Equatable {
    public let replayed: Int64
    public let notFound: [String]
}

public struct QueuePurgeResponse: Codable, Sendable, Equatable {
    public let purged: Int64
}
