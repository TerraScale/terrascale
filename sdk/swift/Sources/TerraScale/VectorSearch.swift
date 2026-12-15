import Foundation

public let terraScaleMaxVectorSearchLimit = 100

public struct VectorSearchOptions: Sendable, Equatable {
    public let `where`: FilterNode?
    public let limit: Int?
    public let request: RequestOptions?

    public init(where filter: FilterNode? = nil, limit: Int? = nil, request: RequestOptions? = nil) {
        self.where = filter
        self.limit = limit
        self.request = request
    }
}

public struct VectorSearchHit: Codable, Sendable, Equatable {
    public let id: String
    public let score: Double

    public init(id: String, score: Double) {
        self.id = id
        self.score = score
    }
}

public struct VectorSearchResponse: Codable, Sendable, Equatable {
    public let items: [VectorSearchHit]

    public init(items: [VectorSearchHit]) {
        self.items = items
    }
}

struct VectorSearchRequest: Encodable, Sendable {
    let field: String
    let vector: [Double]
    let `where`: FilterNode?
    let limit: Int?

    init(field: String, vector: [Double], options: VectorSearchOptions?) throws {
        if field.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            throw vectorSearchInvalid("vectorSearch requires a non-empty field name.")
        }
        if vector.isEmpty || vector.contains(where: { !$0.isFinite }) {
            throw vectorSearchInvalid("vectorSearch requires a non-empty vector of finite numbers.")
        }
        if let limit = options?.limit, limit < 1 || limit > terraScaleMaxVectorSearchLimit {
            throw vectorSearchInvalid("vectorSearch limit must be between 1 and \(terraScaleMaxVectorSearchLimit).")
        }
        self.field = field
        self.vector = vector
        self.where = options?.where
        self.limit = options?.limit
    }
}

private func vectorSearchInvalid(_ message: String) -> TerraScaleError {
    TerraScaleError(kind: .invalid, code: "validation_error", message: message)
}
