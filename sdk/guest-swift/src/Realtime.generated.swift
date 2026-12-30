import FoundationEssentials

enum Realtime {}

struct RealtimePublishInput: Encodable {
    let op = "publish"
    var room: String
    var event: String
    var data: JSONValue?
}

struct RealtimePublishResult: Decodable {
    var delivered: String
}

extension Realtime {
    @discardableResult
    static func publish(_ input: RealtimePublishInput, body: Data = Data()) throws -> RealtimePublishResult {
        try hostCall(ts_realtime, input, body, as: RealtimePublishResult.self).meta
    }
}

struct RealtimePurgeCacheInput: Encodable {
    let op = "purgeCache"
    var tags: [String]?
    var paths: [String]?
}

struct RealtimePurgeCacheResult: Decodable {
    var delivered: String
    var purged: Int64
}

extension Realtime {
    @discardableResult
    static func purgeCache(_ input: RealtimePurgeCacheInput = .init()) throws -> RealtimePurgeCacheResult {
        try hostCall(ts_realtime, input, as: RealtimePurgeCacheResult.self).meta
    }
}
