import Foundation

func listQueuesRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    options: QueueListOptions?
) async throws -> QueueListResponse {
    try requireQueueIntInRange("limit", options?.limit, min: 1, max: terraScaleMaxQueuePage)
    var query: [(String, String)] = []
    if let limit = options?.limit {
        query.append(("limit", String(limit)))
    }
    if let cursor = options?.cursor, !cursor.isEmpty {
        query.append(("cursor", cursor))
    }
    let path = try buildScopedPath(projectId: projectId, segments: ["databases", database, "queues"])
    return try await transport.sendJSON(
        method: "GET",
        path: path,
        query: query,
        options: options?.request,
        as: QueueListResponse.self
    )
}

func listProjectQueuesRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    options: ProjectQueueListOptions?
) async throws -> ProjectQueuesResponse {
    try requireQueueIntInRange("limit", options?.limit, min: 1, max: terraScaleMaxQueuePage)
    var query: [(String, String)] = []
    if let limit = options?.limit {
        query.append(("limit", String(limit)))
    }
    if let cursor = options?.cursor, !cursor.isEmpty {
        query.append(("cursor", cursor))
    }
    if let database = options?.database, !database.isEmpty {
        query.append(("database", database))
    }
    if let search = options?.search, !search.isEmpty {
        query.append(("search", search))
    }
    if let sort = options?.sort {
        query.append(("sort", sort.rawValue))
    }
    let path = try buildScopedPath(projectId: projectId, segments: ["queues"])
    return try await transport.sendJSON(
        method: "GET",
        path: path,
        query: query,
        options: options?.request,
        as: ProjectQueuesResponse.self
    )
}

func getProjectQueueMetricsRequest(
    transport: TerraScaleTransport,
    projectId: String?,
    range: String,
    database: String?,
    options: RequestOptions?
) async throws -> ProjectQueueMetricsResponse {
    guard !range.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
        throw queueInvalid("range must not be empty.")
    }
    var query: [(String, String)] = [("range", range)]
    if let database, !database.isEmpty {
        query.append(("database", database))
    }
    let path = try buildScopedPath(projectId: projectId, segments: ["queue-metrics"])
    return try await transport.sendJSON(
        method: "GET",
        path: path,
        query: query,
        options: options,
        as: ProjectQueueMetricsResponse.self
    )
}

final class SharedJSONCodec: @unchecked Sendable {
    private let state = QueueStateLock()
    private var encoders: [JSONEncoder] = []

    func encode<T: Encodable>(_ value: T) throws -> Data {
        let encoder = state.run { encoders.popLast() } ?? JSONEncoder()
        defer {
            state.run {
                if encoders.count < 32 {
                    encoders.append(encoder)
                }
            }
        }
        return try encoder.encode(value)
    }
}

let sharedJSONCodec = SharedJSONCodec()

final class SharedISO8601Codec: @unchecked Sendable {
    private let lock = NSLock()
    private let fractional: ISO8601DateFormatter
    private let plain: ISO8601DateFormatter

    init() {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        fractional = f
        let p = ISO8601DateFormatter()
        p.formatOptions = [.withInternetDateTime]
        plain = p
    }

    func parse(_ raw: String) -> Date? {
        if let date = parseUTCTimestamp(raw) {
            return date
        }
        lock.lock()
        defer { lock.unlock() }
        return fractional.date(from: raw) ?? plain.date(from: raw)
    }

    func format(_ date: Date) -> String {
        lock.lock()
        defer { lock.unlock() }
        return fractional.string(from: date)
    }
}

let sharedISO8601 = SharedISO8601Codec()

private func parseUTCTimestamp(_ raw: String) -> Date? {
    var text = raw
    return text.withUTF8 { bytes in
        func number(_ start: Int, _ count: Int) -> Int? {
            var value = 0
            for index in start..<(start + count) {
                let digit = bytes[index] &- 0x30
                guard digit <= 9 else { return nil }
                value = value * 10 + Int(digit)
            }
            return value
        }
        guard bytes.count >= 20, bytes[bytes.count - 1] == 0x5A,
              bytes[4] == 0x2D, bytes[7] == 0x2D, bytes[10] == 0x54, bytes[13] == 0x3A, bytes[16] == 0x3A,
              let year = number(0, 4), let month = number(5, 2), let day = number(8, 2),
              let hour = number(11, 2), let minute = number(14, 2), let second = number(17, 2),
              (1...12).contains(month), (1...28).contains(day) || (29...31).contains(day) && dayExists(year, month, day),
              hour < 24, minute < 60, second < 60
        else {
            return nil
        }
        var fraction = 0.0
        if bytes.count > 20 {
            let digits = bytes.count - 21
            guard bytes[19] == 0x2E, (1...9).contains(digits), let part = number(20, digits) else { return nil }
            var scale = 1.0
            for _ in 0..<digits { scale *= 10 }
            fraction = Double(part) / scale
        }
        let shiftedYear = month > 2 ? year : year - 1
        let era = shiftedYear / 400
        let yearOfEra = shiftedYear - era * 400
        let dayOfYear = (153 * (month > 2 ? month - 3 : month + 9) + 2) / 5 + day - 1
        let days = era * 146_097 + yearOfEra * 365 + yearOfEra / 4 - yearOfEra / 100 + dayOfYear - 719_468
        return Date(timeIntervalSince1970: Double(days * 86_400 + hour * 3_600 + minute * 60 + second) + fraction)
    }
}

private func dayExists(_ year: Int, _ month: Int, _ day: Int) -> Bool {
    switch month {
    case 4, 6, 9, 11: return day <= 30
    case 2: return day == 29 && year % 4 == 0 && (year % 100 != 0 || year % 400 == 0)
    default: return true
    }
}
