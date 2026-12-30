import Foundation

public enum TerraScaleErrorKind: String, Sendable, Equatable {
    case http
    case network
    case timeout
    case aborted
    case parse
    case invalid
}

public enum TerraScaleErrorCategory: String, Sendable, Equatable {
    case validation
    case unauthorized
    case planLimitExceeded = "plan_limit_exceeded"
    case forbidden
    case notFound = "not_found"
    case conflict
    case payloadTooLarge = "payload_too_large"
    case rateLimited = "rate_limited"
    case serviceUnavailable = "service_unavailable"
    case server
    case unexpected
    case network
    case timeout
    case aborted
    case parse
    case invalid
}

public let terraScaleNonRetryableCodes: Set<String> = [
    "feature_unavailable",
    "billing_not_configured",
    "provider_not_configured",
    "tiering_disabled",
    "query_timeout",
    "transaction_timeout",
]

public let terraScaleRequestIDHeader = "x-request-id"
public let terraScaleRegionHeader = "x-terrascale-region"
public let terraScaleFailoverHeader = "x-terrascale-failover"

public struct ErrorOperation: Sendable, Equatable {
    public let index: Int
    public let collection: String?
    public let id: String?

    public init(index: Int, collection: String? = nil, id: String? = nil) {
        self.index = index
        self.collection = collection
        self.id = id
    }
}

public struct TerraScaleError: Error, Sendable, Equatable, LocalizedError, CustomStringConvertible {
    public let kind: TerraScaleErrorKind
    public let category: TerraScaleErrorCategory
    public let code: String
    public let message: String
    public let status: Int?
    public let requestId: String?
    public let retryAfterSeconds: Int?
    public let outcomeUnknown: Bool
    public let region: String?
    public let failover: [String]?
    public let operation: ErrorOperation?
    private let retryableOverride: Bool?

    public init(
        kind: TerraScaleErrorKind,
        code: String,
        message: String,
        status: Int? = nil,
        requestId: String? = nil,
        retryAfterSeconds: Int? = nil,
        retryable: Bool? = nil,
        outcomeUnknown: Bool = false,
        region: String? = nil,
        failover: [String]? = nil,
        operation: ErrorOperation? = nil
    ) {
        self.kind = kind
        self.category = categorizeTerraScaleError(kind: kind, status: status)
        self.code = code
        self.message = message
        self.status = status
        self.requestId = requestId
        self.retryAfterSeconds = retryAfterSeconds
        self.retryableOverride = retryable
        self.outcomeUnknown = outcomeUnknown
        self.region = region
        self.failover = failover
        self.operation = operation
    }

    public var isRetryable: Bool {
        if let retryableOverride {
            return retryableOverride
        }
        if outcomeUnknown || terraScaleNonRetryableCodes.contains(code) {
            return false
        }
        switch category {
        case .rateLimited, .serviceUnavailable, .network, .timeout:
            return true
        case .server:
            return status == 502 || status == 504
        case .validation, .unauthorized, .planLimitExceeded, .forbidden, .notFound,
             .conflict, .payloadTooLarge, .unexpected, .aborted, .parse, .invalid:
            return false
        }
    }

    public var isNotFound: Bool { category == .notFound }
    public var isUnauthorized: Bool { category == .unauthorized }
    public var isForbidden: Bool { category == .forbidden }
    public var isConflict: Bool { category == .conflict }
    public var isPreconditionFailed: Bool { status == 412 || code == "precondition_failed" }
    public var isValidation: Bool { category == .validation }
    public var isRateLimited: Bool { category == .rateLimited }

    public var errorDescription: String? { description }

    public var description: String {
        var parts = ["TerraScaleError(\(code)"]
        if let status {
            parts.append(", status: \(status)")
        }
        if let requestId, !requestId.isEmpty {
            parts.append(", requestId: \(requestId)")
        }
        parts.append("): \(message)")
        return parts.joined()
    }

    public func withRetryInfo(retryable: Bool, outcomeUnknown: Bool) -> TerraScaleError {
        TerraScaleError(
            kind: kind,
            code: code,
            message: message,
            status: status,
            requestId: requestId,
            retryAfterSeconds: retryAfterSeconds,
            retryable: retryable,
            outcomeUnknown: outcomeUnknown,
            region: region,
            failover: failover,
            operation: operation
        )
    }
}

public func categorizeTerraScaleError(kind: TerraScaleErrorKind, status: Int?) -> TerraScaleErrorCategory {
    switch kind {
    case .network:
        return .network
    case .timeout:
        return .timeout
    case .aborted:
        return .aborted
    case .parse:
        return .parse
    case .invalid:
        return .invalid
    case .http:
        return categorizeTerraScaleHTTPStatus(status ?? 0)
    }
}

public func categorizeTerraScaleHTTPStatus(_ status: Int) -> TerraScaleErrorCategory {
    switch status {
    case 400, 416, 422:
        return .validation
    case 401:
        return .unauthorized
    case 402:
        return .planLimitExceeded
    case 403:
        return .forbidden
    case 404:
        return .notFound
    case 409, 412:
        return .conflict
    case 413:
        return .payloadTooLarge
    case 429:
        return .rateLimited
    case 503:
        return .serviceUnavailable
    default:
        return status >= 500 ? .server : .unexpected
    }
}

func fallbackHTTPCode(for status: Int) -> String {
    switch status {
    case 400:
        return "bad_request"
    case 401:
        return "unauthorized"
    case 402:
        return "plan_limit_exceeded"
    case 403:
        return "forbidden"
    case 404:
        return "not_found"
    case 409:
        return "conflict"
    case 412:
        return "precondition_failed"
    case 413:
        return "payload_too_large"
    case 416:
        return "invalid_range"
    case 429:
        return "rate_limited"
    case 503:
        return "service_unavailable"
    default:
        return status >= 500 ? "server_error" : "http_error"
    }
}

func parseHTTPError(status: Int, headers: [String: String], bodyData: Data) -> TerraScaleError {
    var normalized = Dictionary<String, String>(minimumCapacity: headers.count)
    for (key, value) in headers {
        normalized[lowercasedASCII(key)] = value
    }
    let bodyText = String(data: bodyData, encoding: .utf8) ?? ""
    let parsed = tryDecodeJSONValue(bodyData)
    let outer = parsed?.objectValue
    let body = outer?["error"]?.objectValue ?? outer
    let code = pickString(body, keys: ["code", "error"]) ?? fallbackHTTPCode(for: status)
    let message = pickString(body, keys: ["message", "error_description", "detail", "title"])
        ?? (body == nil ? plainErrorMessage(status: status, contentType: normalized["content-type"], text: bodyText) : nil)
        ?? statusMessage(status)
    let headerRequestId = normalized[terraScaleRequestIDHeader].map(trimWhitespace)
    let requestId = pickString(body, keys: ["requestId"]) ?? (headerRequestId?.isEmpty == false ? headerRequestId : nil)
    let rawRegion = normalized[terraScaleRegionHeader].map(trimWhitespace)
    let region = rawRegion?.isEmpty == false ? rawRegion : nil
    let failover = parseFailoverRegions(normalized[terraScaleFailoverHeader])
    return TerraScaleError(
        kind: .http,
        code: code,
        message: message,
        status: status,
        requestId: requestId,
        retryAfterSeconds: parseRetryAfterSeconds(normalized["retry-after"]),
        region: region,
        failover: failover,
        operation: errorOperation(body?["operation"])
    )
}

private func errorOperation(_ value: JSONValue?) -> ErrorOperation? {
    guard let value = value?.objectValue, let index = value["index"]?.intValue.flatMap(Int.init(exactly:)) else {
        return nil
    }
    return ErrorOperation(index: index, collection: value["collection"]?.stringValue, id: value["id"]?.stringValue)
}

private func tryDecodeJSONValue(_ data: Data) -> JSONValue? {
    guard !data.isEmpty else {
        return nil
    }
    return try? JSONDecoder().decode(JSONValue.self, from: data)
}

private func pickString(_ object: [String: JSONValue]?, keys: [String]) -> String? {
    guard let object else {
        return nil
    }
    for key in keys {
        if let value = object[key]?.stringValue, !value.isEmpty {
            return value
        }
    }
    return nil
}

private func statusMessage(_ status: Int) -> String {
    "Request failed with status \(status)."
}

private func plainErrorMessage(status: Int, contentType: String?, text: String) -> String? {
    let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
    guard !trimmed.isEmpty else {
        return nil
    }
    let lowerType = (contentType ?? "").lowercased()
    if lowerType.contains("html") || lowerType.contains("xml") || trimmed.hasPrefix("<") {
        let title = extractHTMLTitle(trimmed)
        let summary = title.isEmpty ? statusMessage(status) : title
        return "Upstream returned an HTML error page (HTTP \(status)): \(String(summary.prefix(200)))"
    }
    let cleanedScalars = trimmed.unicodeScalars.filter { scalar in
        let v = scalar.value
        return !((v <= 0x08) || v == 0x0B || v == 0x0C || (v >= 0x0E && v <= 0x1F) || v == 0x7F)
    }
    let cleaned = String(String.UnicodeScalarView(cleanedScalars))
    return String(cleaned.prefix(500))
}

private func extractHTMLTitle(_ html: String) -> String {
    guard let regex = try? NSRegularExpression(pattern: "<title[^>]*>([^<]*)</title>", options: [.caseInsensitive]) else {
        return ""
    }
    let nsRange = NSRange(html.startIndex..<html.endIndex, in: html)
    guard let match = regex.firstMatch(in: html, options: [], range: nsRange),
          match.numberOfRanges > 1,
          let titleRange = Range(match.range(at: 1), in: html) else {
        return ""
    }
    let raw = String(html[titleRange])
    return raw.components(separatedBy: .whitespacesAndNewlines).filter { !$0.isEmpty }.joined(separator: " ")
}

private final class HTTPDateFormatterBox: @unchecked Sendable {
    private let lock = NSLock()
    private let formatter: DateFormatter

    init() {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = TimeZone(secondsFromGMT: 0)
        formatter.dateFormat = "EEE',' dd MMM yyyy HH':'mm':'ss 'GMT'"
        self.formatter = formatter
    }

    func date(from string: String) -> Date? {
        lock.lock()
        defer { lock.unlock() }
        return formatter.date(from: string)
    }
}

private let sharedHTTPDateFormatter = HTTPDateFormatterBox()

private func parseFailoverRegions(_ raw: String?) -> [String]? {
    guard let raw else {
        return nil
    }
    let parts = raw.split(separator: ",")
    var regions: [String] = []
    regions.reserveCapacity(parts.count)
    for part in parts {
        let trimmed = trimWhitespace(String(part))
        if !trimmed.isEmpty {
            regions.append(trimmed)
        }
    }
    return regions.isEmpty ? nil : regions
}

private func parseRetryAfterSeconds(_ raw: String?) -> Int? {
    guard let raw else {
        return nil
    }
    let trimmed = trimWhitespace(raw)
    guard !trimmed.isEmpty else {
        return nil
    }
    let utf8 = trimmed.utf8
    if utf8.allSatisfy({ $0 >= 0x30 && $0 <= 0x39 }) {
        guard let value = parseUInt64ASCII(utf8, from: utf8.startIndex, to: utf8.endIndex) else {
            return Int.max
        }
        return value > UInt64(Int.max) ? Int.max : Int(value)
    }
    guard let date = sharedHTTPDateFormatter.date(from: trimmed) else {
        return nil
    }
    let delta = date.timeIntervalSinceNow
    if delta <= 0 || !delta.isFinite {
        return 0
    }
    let ceiling = ceil(delta)
    if ceiling >= Double(Int.max) {
        return Int.max
    }
    return Int(ceiling)
}
