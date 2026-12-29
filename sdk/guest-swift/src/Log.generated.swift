import FoundationEssentials

enum Log {}

struct LogWriteInput: Encodable {
    let op = "write"
    var level: String
    var message: String
    var fields: [String: JSONValue]?
}

struct LogWriteResult: Decodable {
    var accepted: Bool
    var truncated: Bool
}

extension Log {
    @discardableResult
    static func write(_ input: LogWriteInput) throws -> LogWriteResult {
        try hostCall(ts_log, input, as: LogWriteResult.self).meta
    }
}
