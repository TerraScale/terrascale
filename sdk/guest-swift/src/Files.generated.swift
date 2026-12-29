import FoundationEssentials

enum Files {}

struct FilesPutInput: Encodable {
    let op = "put"
    var bucket: String
    var key: String
    var contentType: String?
    var ifNoneMatch: JSONValue?
}

struct FilesPutResult: Decodable {
    var key: String
    var sizeBytes: Int64
    var sha256: String
    var contentType: String
    var etag: String
    var updatedAt: String
}

extension Files {
    @discardableResult
    static func put(_ input: FilesPutInput, body: Data = Data()) throws -> FilesPutResult {
        try hostCall(ts_files, input, body, as: FilesPutResult.self).meta
    }
}

struct FilesGetInput: Encodable {
    let op = "get"
    var bucket: String
    var key: String
    var offset: Int64?
    var length: Int64?
}

struct FilesGetResult: Decodable {
    var key: String
    var sizeBytes: Int64
    var sha256: String
    var contentType: String
    var etag: String
    var updatedAt: String
}

extension Files {
    @discardableResult
    static func get(_ input: FilesGetInput) throws -> Packet<FilesGetResult> {
        try hostCall(ts_files, input, as: FilesGetResult.self)
    }
}

struct FilesHeadInput: Encodable {
    let op = "head"
    var bucket: String
    var key: String
}

typealias FilesHeadResult = FilesPutResult

extension Files {
    @discardableResult
    static func head(_ input: FilesHeadInput) throws -> FilesHeadResult? {
        try hostCall(ts_files, input, as: FilesHeadResult?.self).meta
    }
}

struct FilesListInput: Encodable {
    let op = "list"
    var bucket: String
    var prefix: String?
    var limit: Int64?
    var cursor: String?
}

typealias FilesListResultItemsItem = FilesPutResult

struct FilesListResult: Decodable {
    var items: [FilesListResultItemsItem]
    var nextCursor: String?
}

extension Files {
    @discardableResult
    static func list(_ input: FilesListInput) throws -> FilesListResult {
        try hostCall(ts_files, input, as: FilesListResult.self).meta
    }
}

struct FilesDeleteInput: Encodable {
    let op = "delete"
    var bucket: String
    var key: String
}

typealias FilesDeleteResult = DbDeleteResult

extension Files {
    @discardableResult
    static func delete(_ input: FilesDeleteInput) throws -> FilesDeleteResult {
        try hostCall(ts_files, input, as: FilesDeleteResult.self).meta
    }
}
