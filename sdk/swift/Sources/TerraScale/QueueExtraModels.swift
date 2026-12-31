import Foundation

public struct QueuePercentiles: Codable, Sendable, Equatable {
    public let p50Ms: Double?
    public let p95Ms: Double?
    public let p99Ms: Double?
    public let samples: Int64

    public init(p50Ms: Double? = nil, p95Ms: Double? = nil, p99Ms: Double? = nil, samples: Int64 = 0) {
        self.p50Ms = p50Ms
        self.p95Ms = p95Ms
        self.p99Ms = p99Ms
        self.samples = samples
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        p50Ms = try c.decodeIfPresent(Double.self, forKey: .p50Ms)
        p95Ms = try c.decodeIfPresent(Double.self, forKey: .p95Ms)
        p99Ms = try c.decodeIfPresent(Double.self, forKey: .p99Ms)
        samples = try c.decodeIfPresent(Int64.self, forKey: .samples) ?? 0
    }
}

public struct QueueMetricTotals: Codable, Sendable, Equatable {
    public let sent: Int64
    public let received: Int64
    public let acknowledged: Int64
    public let retried: Int64
    public let leasesExpired: Int64
    public let deadLettered: Int64
    public let replayed: Int64
    public let purged: Int64
    public let bytesSent: Int64
    public let waitMs: QueuePercentiles
    public let processMs: QueuePercentiles

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        sent = try c.decodeIfPresent(Int64.self, forKey: .sent) ?? 0
        received = try c.decodeIfPresent(Int64.self, forKey: .received) ?? 0
        acknowledged = try c.decodeIfPresent(Int64.self, forKey: .acknowledged) ?? 0
        retried = try c.decodeIfPresent(Int64.self, forKey: .retried) ?? 0
        leasesExpired = try c.decodeIfPresent(Int64.self, forKey: .leasesExpired) ?? 0
        deadLettered = try c.decodeIfPresent(Int64.self, forKey: .deadLettered) ?? 0
        replayed = try c.decodeIfPresent(Int64.self, forKey: .replayed) ?? 0
        purged = try c.decodeIfPresent(Int64.self, forKey: .purged) ?? 0
        bytesSent = try c.decodeIfPresent(Int64.self, forKey: .bytesSent) ?? 0
        waitMs = try c.decodeIfPresent(QueuePercentiles.self, forKey: .waitMs) ?? QueuePercentiles()
        processMs = try c.decodeIfPresent(QueuePercentiles.self, forKey: .processMs) ?? QueuePercentiles()
    }
}

public struct QueueMetricsSeriesPoint: Codable, Sendable, Equatable {
    public let bucketStart: String
    public let sent: Int64
    public let received: Int64
    public let acknowledged: Int64
    public let retried: Int64
    public let leasesExpired: Int64
    public let deadLettered: Int64
    public let replayed: Int64
    public let purged: Int64
    public let bytesSent: Int64
    public let ready: Int64
    public let delayed: Int64
    public let inFlight: Int64
    public let dead: Int64
    public let oldestReadyAgeMs: Int64?
    public let lastReceivedAt: String?
    public let waitMs: QueuePercentiles
    public let processMs: QueuePercentiles

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        bucketStart = try c.decode(String.self, forKey: .bucketStart)
        sent = try c.decodeIfPresent(Int64.self, forKey: .sent) ?? 0
        received = try c.decodeIfPresent(Int64.self, forKey: .received) ?? 0
        acknowledged = try c.decodeIfPresent(Int64.self, forKey: .acknowledged) ?? 0
        retried = try c.decodeIfPresent(Int64.self, forKey: .retried) ?? 0
        leasesExpired = try c.decodeIfPresent(Int64.self, forKey: .leasesExpired) ?? 0
        deadLettered = try c.decodeIfPresent(Int64.self, forKey: .deadLettered) ?? 0
        replayed = try c.decodeIfPresent(Int64.self, forKey: .replayed) ?? 0
        purged = try c.decodeIfPresent(Int64.self, forKey: .purged) ?? 0
        bytesSent = try c.decodeIfPresent(Int64.self, forKey: .bytesSent) ?? 0
        ready = try c.decodeIfPresent(Int64.self, forKey: .ready) ?? 0
        delayed = try c.decodeIfPresent(Int64.self, forKey: .delayed) ?? 0
        inFlight = try c.decodeIfPresent(Int64.self, forKey: .inFlight) ?? 0
        dead = try c.decodeIfPresent(Int64.self, forKey: .dead) ?? 0
        oldestReadyAgeMs = try c.decodeIfPresent(Int64.self, forKey: .oldestReadyAgeMs)
        lastReceivedAt = try c.decodeIfPresent(String.self, forKey: .lastReceivedAt)
        waitMs = try c.decodeIfPresent(QueuePercentiles.self, forKey: .waitMs) ?? QueuePercentiles()
        processMs = try c.decodeIfPresent(QueuePercentiles.self, forKey: .processMs) ?? QueuePercentiles()
    }
}

public struct AnalyticsNodeCoverage: Codable, Sendable, Equatable {
    public let node: String
    public let region: String
}

public struct AnalyticsMissingNode: Codable, Sendable, Equatable {
    public let node: String
    public let region: String
    public let since: String
    public let reason: String
}

public struct AnalyticsCoverage: Codable, Sendable, Equatable {
    public let complete: Bool
    public let nodes: [AnalyticsNodeCoverage]
    public let missing: [AnalyticsMissingNode]
}

public struct QueueMetricsResponse: Codable, Sendable, Equatable {
    public let projectId: String
    public let database: String
    public let queue: String
    public let range: String
    public let observedAt: String?
    public let totals: QueueMetricTotals
    public let previousTotals: QueueMetricTotals
    public let series: [QueueMetricsSeriesPoint]
    public let coverage: AnalyticsCoverage?
}

public struct QueueErrorGroup: Codable, Sendable, Equatable {
    public let signature: String
    public let count: Int
    public let firstSeenAt: String
    public let lastSeenAt: String
    public let exampleMessageId: String
    public let exampleError: String?
}

public struct QueueErrorsResponse: Codable, Sendable, Equatable {
    public let projectId: String
    public let database: String
    public let queue: String
    public let scanned: Int
    public let truncated: Bool
    public let groups: [QueueErrorGroup]
}

public enum ProjectQueueSort: String, Sendable, Equatable {
    case problems
    case depth
    case throughput
    case failures
    case name
}

public struct ProjectQueueListOptions: Sendable, Equatable {
    public let limit: Int?
    public let cursor: String?
    public let database: String?
    public let search: String?
    public let sort: ProjectQueueSort?
    public let request: RequestOptions?

    public init(
        limit: Int? = nil,
        cursor: String? = nil,
        database: String? = nil,
        search: String? = nil,
        sort: ProjectQueueSort? = nil,
        request: RequestOptions? = nil
    ) {
        self.limit = limit
        self.cursor = cursor
        self.database = database
        self.search = search
        self.sort = sort
        self.request = request
    }
}

public struct ProjectQueueEntry: Codable, Sendable, Equatable {
    public let database: String
    public let name: String
    public let ready: Int64
    public let delayed: Int64
    public let inFlight: Int64
    public let dead: Int64
    public let oldestReadyAgeMs: Int64?
    public let lastReceivedAt: String?
    public let sent24h: Int64
    public let received24h: Int64
    public let acknowledged24h: Int64
    public let retried24h: Int64
    public let leasesExpired24h: Int64
    public let deadLettered24h: Int64
    public let replayed24h: Int64
    public let purged24h: Int64
    public let bytesSent24h: Int64
    public let waitP95Ms: Double?
    public let processP95Ms: Double?
    public let observedAt: String
    public let sentHourly24h: [Int64]?
}

public struct ProjectQueueOther: Codable, Sendable, Equatable {
    public let sent24h: Int64
    public let acknowledged24h: Int64
    public let deadLettered24h: Int64
    public let ready: Int64
    public let delayed: Int64
    public let inFlight: Int64
    public let dead: Int64
}

public struct ProjectQueuesResponse: Codable, Sendable, Equatable {
    public let projectId: String
    public let queues: [ProjectQueueEntry]
    public let nextCursor: String?
    public let observedAt: String?
    public let coverage: AnalyticsCoverage?
    public let other: ProjectQueueOther?
}

public struct QueueRankingItem: Codable, Sendable, Equatable {
    public let database: String
    public let name: String
    public let sent: Int64
    public let acknowledged: Int64
    public let retried: Int64
    public let leasesExpired: Int64
    public let deadLettered: Int64
    public let bytesSent: Int64
    public let waitP95Ms: Double?
    public let processP95Ms: Double?
    public let ready: Int64
    public let dead: Int64
}

public struct ProjectQueueMetricsResponse: Codable, Sendable, Equatable {
    public let projectId: String
    public let range: String
    public let database: String?
    public let observedAt: String?
    public let totals: QueueMetricTotals
    public let previousTotals: QueueMetricTotals
    public let series: [QueueMetricsSeriesPoint]
    public let topByVolume: [QueueRankingItem]
    public let topByFailures: [QueueRankingItem]
    public let topByWaitingTime: [QueueRankingItem]
    public let coverage: AnalyticsCoverage?
}

public enum TransactionOpKind: String, Codable, Sendable, Equatable {
    case create = "Create"
    case update = "Update"
    case upsert = "Upsert"
    case delete = "Delete"
    case enqueue = "Enqueue"
    case ack = "Ack"
    case check = "Check"
    case publish = "Publish"
}

public struct TransactionOperation: Codable, Sendable, Equatable {
    public let op: TransactionOpKind
    public let collection: String
    public let id: String?
    public let data: JSONValue?
    public let ifExists: Bool?
    public let ifUpdatedAt: String?

    public init(
        op: TransactionOpKind,
        collection: String,
        id: String? = nil,
        data: JSONValue? = nil,
        ifExists: Bool? = nil,
        ifUpdatedAt: String? = nil
    ) {
        self.op = op
        self.collection = collection
        self.id = id
        self.data = data
        self.ifExists = ifExists
        self.ifUpdatedAt = ifUpdatedAt
    }

    public static func enqueue(
        queue: String,
        body: JSONValue,
        delayMs: Int64? = nil,
        deliverAt: String? = nil,
        deduplicationId: String? = nil,
        group: String? = nil,
        tenant: String? = nil,
        replaceDuplicate: Bool = false,
        priority: Int? = nil,
        expiresInMs: Int64? = nil
    ) -> TransactionOperation {
        message(
            .enqueue, queue, body, delayMs, deliverAt, deduplicationId, group, tenant, replaceDuplicate, priority, expiresInMs
        )
    }

    public static func publish(
        topic: String,
        body: JSONValue,
        delayMs: Int64? = nil,
        deliverAt: String? = nil,
        deduplicationId: String? = nil,
        group: String? = nil,
        tenant: String? = nil,
        replaceDuplicate: Bool = false,
        priority: Int? = nil,
        expiresInMs: Int64? = nil
    ) -> TransactionOperation {
        message(
            .publish, topic, body, delayMs, deliverAt, deduplicationId, group, tenant, replaceDuplicate, priority, expiresInMs
        )
    }

    private static func message(
        _ op: TransactionOpKind,
        _ name: String,
        _ body: JSONValue,
        _ delayMs: Int64?,
        _ deliverAt: String?,
        _ deduplicationId: String?,
        _ group: String?,
        _ tenant: String?,
        _ replaceDuplicate: Bool,
        _ priority: Int?,
        _ expiresInMs: Int64?
    ) -> TransactionOperation {
        var payload: [String: JSONValue] = ["body": body]
        payload["delayMs"] = delayMs.map { .int($0) }
        payload["deliverAt"] = deliverAt.map { .string($0) }
        payload["deduplicationId"] = deduplicationId.map { .string($0) }
        payload["group"] = group.map { .string($0) }
        payload["tenant"] = tenant.map { .string($0) }
        payload["onDuplicate"] = replaceDuplicate ? .string("replace") : nil
        payload["priority"] = priority.map { .int(Int64($0)) }
        payload["expiresInMs"] = expiresInMs.map { .int($0) }
        return TransactionOperation(op: op, collection: name, data: .object(payload))
    }

    public static func ack(
        queue: String,
        id: String,
        lease: String
    ) -> TransactionOperation {
        TransactionOperation(op: .ack, collection: queue, id: id, data: .object(["lease": .string(lease)]))
    }

    public static func check(
        collection: String,
        id: String,
        ifUpdatedAt: String
    ) -> TransactionOperation {
        TransactionOperation(op: .check, collection: collection, id: id, ifUpdatedAt: ifUpdatedAt)
    }
}

public struct TransactionResultItem: Codable, Sendable {
    public let op: String
    public let collection: String
    public let id: String
    public let document: StoredDocument<[String: JSONValue]>?
    public let missing: Bool?
    public let updatedAt: String?
}

public struct TransactionResponse: Codable, Sendable {
    public let results: [TransactionResultItem]
}
