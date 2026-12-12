import Foundation

public enum SortDirection: String, Sendable, Equatable, Codable {
    case asc = "Asc"
    case desc = "Desc"
}

public struct SortSpec: Sendable, Equatable, Codable {
    public let field: String
    public let direction: SortDirection

    public init(field: String, direction: SortDirection = .asc) {
        self.field = field
        self.direction = direction
    }

    public static func parse(_ shorthand: String) -> SortSpec {
        let trimmed = shorthand.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.hasPrefix("-") {
            return SortSpec(field: String(trimmed.dropFirst()), direction: .desc)
        }
        if trimmed.hasPrefix("+") {
            return SortSpec(field: String(trimmed.dropFirst()), direction: .asc)
        }
        return SortSpec(field: trimmed, direction: .asc)
    }

    func toJSONValue() -> JSONValue {
        .object([
            "field": .string(field),
            "direction": .string(direction.rawValue),
        ])
    }
}

public struct StoredDocument<T: Codable & Sendable>: Codable, Sendable {
    public let id: String
    public let createdAt: String
    public let updatedAt: String
    public let data: T

    public init(id: String, createdAt: String, updatedAt: String, data: T) {
        self.id = id
        self.createdAt = createdAt
        self.updatedAt = updatedAt
        self.data = data
    }
}

extension StoredDocument: Equatable where T: Equatable {}

public struct QueryResponse<T: Codable & Sendable>: Codable, Sendable {
    public let items: [StoredDocument<T>]
    public let total: Int
    public let limit: Int
    public let offset: Int
    public let nextCursor: String?

    public init(
        items: [StoredDocument<T>],
        total: Int,
        limit: Int,
        offset: Int,
        nextCursor: String? = nil
    ) {
        self.items = items
        self.total = total
        self.limit = limit
        self.offset = offset
        self.nextCursor = nextCursor
    }
}

extension QueryResponse: Equatable where T: Equatable {}

public struct DeletedResponse: Codable, Sendable, Equatable {
    public let id: String
    public let deleted: Bool

    public init(id: String, deleted: Bool) {
        self.id = id
        self.deleted = deleted
    }
}

public struct RequestOptions: Sendable, Equatable {
    public let timeout: TimeInterval?
    public let maxAttempts: Int?
    public let headers: [String: String]?

    public init(
        timeout: TimeInterval? = nil,
        maxAttempts: Int? = nil,
        headers: [String: String]? = nil
    ) {
        self.timeout = timeout
        self.maxAttempts = maxAttempts
        self.headers = headers
    }
}

public struct GetDocumentOptions: Sendable, Equatable {
    public let include: [String]?
    public let select: [String]?
    public let request: RequestOptions?

    public init(
        include: [String]? = nil,
        select: [String]? = nil,
        request: RequestOptions? = nil
    ) {
        self.include = include
        self.select = select
        self.request = request
    }
}

public struct WriteConditionOptions: Sendable, Equatable {
    public let expectedUpdatedAt: String?
    public let request: RequestOptions?

    public init(expectedUpdatedAt: String? = nil, request: RequestOptions? = nil) {
        self.expectedUpdatedAt = expectedUpdatedAt
        self.request = request
    }

    public init(expectedUpdatedAtDate: Date, request: RequestOptions? = nil) {
        self.expectedUpdatedAt = formatISO8601Date(expectedUpdatedAtDate)
        self.request = request
    }
}

public struct UpdateDocumentOptions: Sendable, Equatable {
    public let expectedUpdatedAt: String?
    public let unset: [String]?
    public let request: RequestOptions?

    public init(
        expectedUpdatedAt: String? = nil,
        unset: [String]? = nil,
        request: RequestOptions? = nil
    ) {
        self.expectedUpdatedAt = expectedUpdatedAt
        self.unset = unset
        self.request = request
    }

    public init(
        expectedUpdatedAtDate: Date,
        unset: [String]? = nil,
        request: RequestOptions? = nil
    ) {
        self.expectedUpdatedAt = formatISO8601Date(expectedUpdatedAtDate)
        self.unset = unset
        self.request = request
    }
}
