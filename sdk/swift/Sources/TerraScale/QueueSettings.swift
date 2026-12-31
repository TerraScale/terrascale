import Foundation

extension QueueSendOptions {
    var isIdempotent: Bool {
        deduplicationId != nil && !replaceDuplicate
    }
}

extension QueueBatchMessage {
    var sendOptions: QueueSendOptions {
        QueueSendOptions(
            delayMs: delayMs,
            deliverAt: deliverAt,
            deduplicationId: deduplicationId,
            group: group,
            tenant: tenant,
            replaceDuplicate: replaceDuplicate,
            priority: priority,
            expiresInMs: expiresInMs
        )
    }
}

extension QueueHandle {
    public func configure(_ configuration: QueueConfiguration, options: RequestOptions? = nil) async throws -> QueueStats {
        try requireQueueIntInRange("maxAttempts", configuration.maxAttempts, min: 1, max: terraScaleMaxQueueAttempts)
        try requireQueueIntInRange(
            "visibilitySeconds",
            configuration.visibilitySeconds,
            min: 1,
            max: terraScaleMaxQueueVisibilitySeconds
        )
        try requireQueueIntInRange("deduplicationSeconds", configuration.deduplicationSeconds, min: 1, max: 604_800)
        try requireQueueIntInRange("maxInFlight", configuration.maxInFlight, min: 0, max: 100_000)
        try requireQueueIntInRange("rateLimit.messages", configuration.rateLimit?.messages, min: 0, max: 1_000_000)
        try requireQueueIntInRange("rateLimit.seconds", configuration.rateLimit?.seconds, min: 1, max: 3_600)
        var parts: [String] = []
        func add(_ name: String, _ value: Any?) {
            if let value {
                parts.append("\"\(name)\":\(value)")
            }
        }
        add("maxAttempts", configuration.maxAttempts)
        add("visibilitySeconds", configuration.visibilitySeconds)
        add("paused", configuration.paused)
        add("deduplicationSeconds", configuration.deduplicationSeconds)
        add("contentDeduplication", configuration.contentDeduplication)
        add("dropExpired", configuration.dropExpired)
        add("maxInFlight", configuration.maxInFlight)
        add("rateLimit", configuration.rateLimit.map { "{\"messages\":\($0.messages),\"seconds\":\($0.seconds)}" })
        return try await transport.sendJSON(
            method: "PATCH",
            path: try paths().base,
            bodyData: Data("{\(parts.joined(separator: ","))}".utf8),
            idempotent: true,
            options: options,
            as: QueueStats.self
        )
    }

    public func pause(options: RequestOptions? = nil) async throws -> QueueStats {
        try await configure(QueueConfiguration(paused: true), options: options)
    }

    public func resume(options: RequestOptions? = nil) async throws -> QueueStats {
        try await configure(QueueConfiguration(paused: false), options: options)
    }

    public func cancel(_ id: String, options: RequestOptions? = nil) async throws -> QueueMutation {
        guard !id.isEmpty else {
            throw queueInvalid("Message id must not be empty.")
        }
        return try await transport.sendJSON(
            method: "DELETE",
            path: try appendPathSegment(try paths().messages, segment: id),
            options: options,
            as: QueueMutation.self
        )
    }
}
