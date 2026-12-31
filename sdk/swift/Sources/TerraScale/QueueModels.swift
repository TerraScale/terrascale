import Foundation

public let terraScaleQueueCodeLeaseLost = "lease_lost"
public let terraScaleMaxQueueBodyBytes = 256 * 1024
public let terraScaleMaxQueueBatch = 250
public let terraScaleMaxQueueReceive = 250
public let terraScaleMaxQueuePage = 100
public let terraScaleMaxTopicBatch = 100
public let terraScaleMaxQueuePriority = 9
public let terraScaleMaxQueueExpiryMs: Int64 = 14 * 86_400_000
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
    public let paused: Bool
    public let deduplicationSeconds: Int
    public let contentDeduplication: Bool
    public let dropExpired: Bool
    public let deadReasons: [String: Int64]?
    public let maxInFlight: Int?
    public let rateLimit: QueueRateLimit?
    public let topics: [QueueSubscription]?

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        name = try c.decode(String.self, forKey: .name)
        ready = try c.decode(Int64.self, forKey: .ready)
        delayed = try c.decode(Int64.self, forKey: .delayed)
        inFlight = try c.decode(Int64.self, forKey: .inFlight)
        dead = try c.decode(Int64.self, forKey: .dead)
        expiredLeases = try c.decode(Int64.self, forKey: .expiredLeases)
        oldestReadyAt = try c.decodeIfPresent(String.self, forKey: .oldestReadyAt)
        oldestExpiredLeaseAt = try c.decodeIfPresent(String.self, forKey: .oldestExpiredLeaseAt)
        lastReceivedAt = try c.decodeIfPresent(String.self, forKey: .lastReceivedAt)
        maxAttempts = try c.decode(Int.self, forKey: .maxAttempts)
        visibilitySeconds = try c.decode(Int.self, forKey: .visibilitySeconds)
        enqueued = try c.decode(Int64.self, forKey: .enqueued)
        acknowledged = try c.decode(Int64.self, forKey: .acknowledged)
        paused = try c.decodeIfPresent(Bool.self, forKey: .paused) ?? false
        deduplicationSeconds = try c.decodeIfPresent(Int.self, forKey: .deduplicationSeconds) ?? 86_400
        contentDeduplication = try c.decodeIfPresent(Bool.self, forKey: .contentDeduplication) ?? false
        dropExpired = try c.decodeIfPresent(Bool.self, forKey: .dropExpired) ?? false
        deadReasons = try c.decodeIfPresent([String: Int64].self, forKey: .deadReasons)
        maxInFlight = try c.decodeIfPresent(Int.self, forKey: .maxInFlight)
        rateLimit = try c.decodeIfPresent(QueueRateLimit.self, forKey: .rateLimit)
        topics = try c.decodeIfPresent([QueueSubscription].self, forKey: .topics)
    }
}

public struct QueueRateLimit: Codable, Sendable, Equatable {
    public let messages: Int
    public let seconds: Int

    public init(messages: Int, seconds: Int = 1) {
        self.messages = messages
        self.seconds = seconds
    }
}

public struct QueueSubscription: Codable, Sendable, Equatable {
    public let topic: String
    public let filter: [String: JSONValue]?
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
    public let paused: Bool?
    public let deduplicationSeconds: Int?
    public let contentDeduplication: Bool?
    public let dropExpired: Bool?
    public let maxInFlight: Int?
    public let rateLimit: QueueRateLimit?

    public init(
        maxAttempts: Int? = nil,
        visibilitySeconds: Int? = nil,
        paused: Bool? = nil,
        deduplicationSeconds: Int? = nil,
        contentDeduplication: Bool? = nil,
        maxInFlight: Int? = nil,
        rateLimit: QueueRateLimit? = nil,
        dropExpired: Bool? = nil
    ) {
        self.maxAttempts = maxAttempts
        self.visibilitySeconds = visibilitySeconds
        self.paused = paused
        self.deduplicationSeconds = deduplicationSeconds
        self.contentDeduplication = contentDeduplication
        self.dropExpired = dropExpired
        self.maxInFlight = maxInFlight
        self.rateLimit = rateLimit
    }
}

public struct QueueSendOptions: Sendable, Equatable {
    public let delayMs: Int64?
    public let deliverAt: String?
    public let deduplicationId: String?
    public let group: String?
    public let tenant: String?
    public let replaceDuplicate: Bool
    public let priority: Int?
    public let expiresInMs: Int64?
    public let request: RequestOptions?

    public init(
        delayMs: Int64? = nil,
        deliverAt: String? = nil,
        deduplicationId: String? = nil,
        group: String? = nil,
        tenant: String? = nil,
        replaceDuplicate: Bool = false,
        priority: Int? = nil,
        expiresInMs: Int64? = nil,
        request: RequestOptions? = nil
    ) {
        self.delayMs = delayMs
        self.deliverAt = deliverAt
        self.deduplicationId = deduplicationId
        self.group = group
        self.tenant = tenant
        self.replaceDuplicate = replaceDuplicate
        self.priority = priority
        self.expiresInMs = expiresInMs
        self.request = request
    }

    public init(
        delayMs: Int64? = nil,
        deliverAt: Date,
        deduplicationId: String? = nil,
        group: String? = nil,
        tenant: String? = nil,
        replaceDuplicate: Bool = false,
        priority: Int? = nil,
        expiresInMs: Int64? = nil,
        request: RequestOptions? = nil
    ) {
        self.init(
            delayMs: delayMs,
            deliverAt: formatISO8601(deliverAt),
            deduplicationId: deduplicationId,
            group: group,
            tenant: tenant,
            replaceDuplicate: replaceDuplicate,
            priority: priority,
            expiresInMs: expiresInMs,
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
    public let tenant: String?
    public let replaceDuplicate: Bool
    public let priority: Int?
    public let expiresInMs: Int64?

    public init(
        body: T,
        delayMs: Int64? = nil,
        deliverAt: String? = nil,
        deduplicationId: String? = nil,
        group: String? = nil,
        tenant: String? = nil,
        replaceDuplicate: Bool = false,
        priority: Int? = nil,
        expiresInMs: Int64? = nil
    ) {
        self.body = body
        self.delayMs = delayMs
        self.deliverAt = deliverAt
        self.deduplicationId = deduplicationId
        self.group = group
        self.tenant = tenant
        self.replaceDuplicate = replaceDuplicate
        self.priority = priority
        self.expiresInMs = expiresInMs
    }
}

public struct QueueSent: Codable, Sendable, Equatable {
    public let id: String
    public let duplicate: Bool
    public let replaced: String?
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

public struct QueueReleaseResponse: Codable, Sendable, Equatable {
    public let released: Int
    public let lost: [String]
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
    public let tenant: String?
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
    public let more: Bool?
}

public struct QueueImportResult: Decodable, Sendable, Equatable {
    public let queues: Int64
    public let messagesImported: Int64
    public let messagesSkipped: Int64
    public let dedupKeysImported: Int64
    public let dedupKeysSkipped: Int64
}
