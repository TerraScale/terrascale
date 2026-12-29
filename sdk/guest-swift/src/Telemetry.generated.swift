import FoundationEssentials

enum Telemetry {}

struct TelemetryCaptureErrorInput: Encodable {
    let op = "captureError"
    var message: String
    var type: String
    var level: String?
    var stack: String?
    var fingerprint: [String]?
    var tags: [String: JSONValue]?
    var extra: [String: JSONValue]?
}

struct TelemetryCaptureErrorResult: Decodable {
    var id: String
}

extension Telemetry {
    @discardableResult
    static func captureError(_ input: TelemetryCaptureErrorInput) throws -> TelemetryCaptureErrorResult {
        try hostCall(ts_telemetry, input, as: TelemetryCaptureErrorResult.self).meta
    }
}

struct TelemetryEventInput: Encodable {
    let op = "event"
    var name: String
    var properties: [String: JSONValue]?
}

struct TelemetryEventResult: Decodable {

}

extension Telemetry {
    @discardableResult
    static func event(_ input: TelemetryEventInput) throws -> TelemetryEventResult {
        try hostCall(ts_telemetry, input, as: TelemetryEventResult.self).meta
    }
}

struct TelemetryMetricInput: Encodable {
    let op = "metric"
    var name: String
    var kind: String
    var value: Double
    var tags: [String: JSONValue]?
}

typealias TelemetryMetricResult = TelemetryEventResult

extension Telemetry {
    @discardableResult
    static func metric(_ input: TelemetryMetricInput) throws -> TelemetryMetricResult {
        try hostCall(ts_telemetry, input, as: TelemetryMetricResult.self).meta
    }
}

struct TelemetrySpanInput: Encodable {
    let op = "span"
    var name: String
    var startAgoUs: Int64
    var durationUs: Int64
    var parent: String?
    var attributes: [String: JSONValue]?
}

struct TelemetrySpanResult: Decodable {
    var accepted: Bool
}

extension Telemetry {
    @discardableResult
    static func span(_ input: TelemetrySpanInput) throws -> TelemetrySpanResult {
        try hostCall(ts_telemetry, input, as: TelemetrySpanResult.self).meta
    }
}
