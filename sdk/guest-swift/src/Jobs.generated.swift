import FoundationEssentials

enum Jobs {}

struct JobsScheduleInput: Encodable {
    let op = "schedule"
    var export: String
    var payload: JSONValue?
    var runAt: JSONValue?
    var delaySeconds: Double?
    var maxAttempts: Int64?
    var dedupeKey: String?
}

struct JobsScheduleResult: Decodable {
    var id: String
    var dueAt: String
    var deduplicated: Bool
}

extension Jobs {
    @discardableResult
    static func schedule(_ input: JobsScheduleInput) throws -> JobsScheduleResult {
        try hostCall(ts_jobs, input, as: JobsScheduleResult.self).meta
    }
}

struct JobsCancelInput: Encodable {
    let op = "cancel"
    var id: String
}

struct JobsCancelResult: Decodable {
    var id: String
    var cancelled: Bool
    var alreadyCancelled: Bool
}

extension Jobs {
    @discardableResult
    static func cancel(_ input: JobsCancelInput) throws -> JobsCancelResult {
        try hostCall(ts_jobs, input, as: JobsCancelResult.self).meta
    }
}

struct JobsGetInput: Encodable {
    let op = "get"
    var id: String
}

struct JobsGetResult: Decodable {
    var id: String
    var export: String
    var payload: JSONValue
    var dueAt: String
    var state: String
    var attempts: Int64
    var maxAttempts: Int64
    var createdAt: String
    var updatedAt: String
    var dedupeKey: String?
    var lastError: String?
    var finishedAt: String?
}

extension Jobs {
    @discardableResult
    static func get(_ input: JobsGetInput) throws -> JobsGetResult {
        try hostCall(ts_jobs, input, as: JobsGetResult.self).meta
    }
}
