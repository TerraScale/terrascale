import FoundationEssentials

func fatalError(_ message: @autoclosure () -> String = "", file: StaticString = #fileID, line: UInt = #line) -> Never {
    let location = "\(file):\(line):1"
    _ = try? Telemetry.captureError(.init(message: "Swift fatal error at " + location, type: "FatalError", stack: "    at fatalError (" + location + ")"))
    Swift.fatalError("Swift fatal error", file: file, line: line)
}

extension Telemetry {
    static func span<R>(_ name: String, _ operation: () throws -> R) rethrows -> R {
        let start = ContinuousClock.now
        var failed = true
        defer {
            let elapsed = (ContinuousClock.now - start).components
            let us = elapsed.seconds * 1_000_000 + elapsed.attoseconds / 1_000_000_000_000
            _ = try? span(.init(name: name, startAgoUs: us, durationUs: us,
                               attributes: failed ? ["error": .string("true")] : nil))
        }
        let result = try operation()
        failed = false
        return result
    }
}

extension Queues {
    @discardableResult
    static func send<T: Encodable>(_ queue: String, payload: T, delaySeconds: Double? = nil, dedupeKey: String? = nil) throws -> QueuesSendResult {
        try send(.init(queue: queue, payload: .encode(payload), delaySeconds: delaySeconds, dedupeKey: dedupeKey))
    }
}
