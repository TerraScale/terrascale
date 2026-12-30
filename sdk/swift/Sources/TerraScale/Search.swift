import Foundation

public let terraScaleMaxSearchLimit = 200
public let terraScaleMaxSearchIdsLimit = 1000
private let defaultSearchLimit = 20

public enum SearchMatch: String, Codable, Sendable, Equatable {
    case all
    case any
}

public enum SearchLanguage: String, Codable, Sendable, Equatable {
    case pt
    case en
}

public struct SearchVector: Codable, Sendable, Equatable {
    public let field: String
    public let vector: [Double]

    public init(field: String, vector: [Double]) {
        self.field = field
        self.vector = vector
    }
}

public struct SearchOptions: Sendable, Equatable {
    public let limit: Int?
    public let offset: Int?
    public let `where`: FilterNode?
    public let include: [IncludeSpec]?
    public let select: [String]?
    public let includeTotal: Bool?
    public let match: SearchMatch?
    public let languages: [SearchLanguage]?
    public let scores: Bool?
    public let vector: SearchVector?
    public let request: RequestOptions?

    public init(
        limit: Int? = nil,
        offset: Int? = nil,
        where filter: FilterNode? = nil,
        include: [IncludeSpec]? = nil,
        select: [String]? = nil,
        includeTotal: Bool? = nil,
        match: SearchMatch? = nil,
        languages: [SearchLanguage]? = nil,
        scores: Bool? = nil,
        vector: SearchVector? = nil,
        request: RequestOptions? = nil
    ) {
        self.limit = limit
        self.offset = offset
        self.where = filter
        self.include = include
        self.select = select
        self.includeTotal = includeTotal
        self.match = match
        self.languages = languages
        self.scores = scores
        self.vector = vector
        self.request = request
    }
}

public struct SearchIdsOptions: Sendable, Equatable {
    public let limit: Int?
    public let offset: Int?
    public let `where`: FilterNode?
    public let includeTotal: Bool?
    public let match: SearchMatch?
    public let languages: [SearchLanguage]?
    public let vector: SearchVector?
    public let request: RequestOptions?

    public init(
        limit: Int? = nil,
        offset: Int? = nil,
        where filter: FilterNode? = nil,
        includeTotal: Bool? = nil,
        match: SearchMatch? = nil,
        languages: [SearchLanguage]? = nil,
        vector: SearchVector? = nil,
        request: RequestOptions? = nil
    ) {
        self.limit = limit
        self.offset = offset
        self.where = filter
        self.includeTotal = includeTotal
        self.match = match
        self.languages = languages
        self.vector = vector
        self.request = request
    }
}

public struct SearchHit: Codable, Sendable, Equatable {
    public let id: String
    public let score: Double

    public init(id: String, score: Double) {
        self.id = id
        self.score = score
    }
}

public struct SearchHits: Codable, Sendable, Equatable {
    public let items: [SearchHit]
    public let total: Int
    public let limit: Int
    public let offset: Int

    public init(items: [SearchHit], total: Int, limit: Int, offset: Int) {
        self.items = items
        self.total = total
        self.limit = limit
        self.offset = offset
    }
}

struct SearchCall {
    let query: String
    let options: SearchOptions
    let idsOnly: Bool

    init(query: String, options: SearchOptions?) throws {
        try self.init(query: query, options: options ?? SearchOptions(), idsOnly: false)
    }

    init(query: String, idsOptions options: SearchIdsOptions?) throws {
        try self.init(
            query: query,
            options: SearchOptions(
                limit: options?.limit,
                offset: options?.offset,
                where: options?.where,
                includeTotal: options?.includeTotal,
                match: options?.match,
                languages: options?.languages,
                vector: options?.vector,
                request: options?.request
            ),
            idsOnly: true
        )
    }

    private init(query: String, options: SearchOptions, idsOnly: Bool) throws {
        let method = idsOnly ? "searchIds" : "search"
        let maxLimit = idsOnly ? terraScaleMaxSearchIdsLimit : terraScaleMaxSearchLimit
        if isBlankString(query) {
            throw searchInvalid("\(method) requires a non-empty query.")
        }
        if let limit = options.limit, limit < 1 || limit > maxLimit {
            throw searchInvalid("\(method) limit must be between 1 and \(maxLimit).")
        }
        if let offset = options.offset, offset < 0 {
            throw searchInvalid("\(method) offset must be at least 0.")
        }
        if let vector = options.vector {
            if isBlankString(vector.field) {
                throw searchInvalid("\(method) requires a non-empty vector field name.")
            }
            if vector.vector.isEmpty || vector.vector.contains(where: { !$0.isFinite }) {
                throw searchInvalid("\(method) requires a non-empty vector of finite numbers.")
            }
        }
        self.query = query
        self.options = options
        self.idsOnly = idsOnly
    }

    func queryParams() -> [(String, String)]? {
        guard options.vector == nil,
              let include = encodeSimpleIncludes(options.include),
              let select = encodeSimpleSelect(options.select) else {
            return nil
        }
        var params: [(String, String)] = []
        params.reserveCapacity(11)
        if idsOnly {
            params.append(("idsOnly", "true"))
        }
        if let include {
            params.append(("include", include))
        }
        if options.includeTotal == false {
            params.append(("includeTotal", "false"))
        }
        if let languages = options.languages, !languages.isEmpty {
            params.append(("languages", languages.map(\.rawValue).joined(separator: ",")))
        }
        if let limit = options.limit, limit != defaultSearchLimit {
            params.append(("limit", String(limit)))
        }
        if options.match == .any {
            params.append(("match", SearchMatch.any.rawValue))
        }
        if let offset = options.offset, offset != 0 {
            params.append(("offset", String(offset)))
        }
        params.append(("q", query))
        if options.scores == true {
            params.append(("scores", "true"))
        }
        if let select {
            params.append(("select", select))
        }
        if let filter = options.where {
            guard let canonical = filter.canonicalJSONString() else {
                return nil
            }
            params.append(("where", canonical))
        }
        guard encodedQueryLength(params, stopAfter: terraScaleMaxGetQueryLength) <= terraScaleMaxGetQueryLength else {
            return nil
        }
        return params
    }

    func body() throws -> Data {
        var writer = JSONObjectWriter(capacity: 256 + (options.vector?.vector.count ?? 0) * 20)
        writer.string("query", query)
        if idsOnly {
            writer.bool("idsOnly", true)
        }
        writer.string("match", options.match?.rawValue)
        writer.bool("scores", options.scores)
        writer.int("limit", options.limit)
        writer.int("offset", options.offset)
        writer.bool("includeTotal", options.includeTotal)
        let encoded = writer.list("languages", nonEmpty(options.languages)) { language, out in
            appendJSONString(language.rawValue, to: &out)
            return true
        } && writer.list("select", nonEmpty(options.select)) { field, out in
            appendJSONString(field, to: &out)
            return true
        } && writer.list("include", nonEmpty(options.include)) { $0.appendJSON(to: &$1) }
            && writer.filter("where", options.where)
        guard encoded else {
            throw searchInvalid("The search request holds a number that is not finite.")
        }
        if let vector = options.vector {
            writer.key("vector")
            var nested = JSONObjectWriter(capacity: 64 + vector.vector.count * 20)
            nested.string("field", vector.field)
            _ = nested.list("vector", vector.vector, appendJSONNumber)
            writer.bytes.append(contentsOf: nested.finish())
        }
        return writer.finish()
    }
}

private func nonEmpty<V>(_ values: [V]?) -> [V]? {
    values?.isEmpty == true ? nil : values
}

private func searchInvalid(_ message: String) -> TerraScaleError {
    TerraScaleError(kind: .invalid, code: "validation_error", message: message)
}

extension SearchHits: JSONReadable {
    static func read(from reader: inout JSONReader) throws -> SearchHits {
        var items: [SearchHit]?
        var total: Int?
        var limit: Int?
        var offset: Int?
        try reader.object { reader, key in
            switch key {
            case "items":
                try reader.set(&items) { try $0.list(SearchHit.read) }
            case "total":
                try reader.set(&total) { try $0.int() }
            case "limit":
                try reader.set(&limit) { try $0.int() }
            case "offset":
                try reader.set(&offset) { try $0.int() }
            default:
                _ = try reader.value()
            }
        }
        return SearchHits(
            items: try requireField(items),
            total: try requireField(total),
            limit: try requireField(limit),
            offset: try requireField(offset)
        )
    }
}

extension SearchHit: JSONReadable {
    static func read(from reader: inout JSONReader) throws -> SearchHit {
        var id: String?
        var score: Double?
        try reader.object { reader, key in
            switch key {
            case "id":
                try reader.set(&id) { try $0.string() }
            case "score":
                try reader.set(&score) { try $0.double() }
            default:
                _ = try reader.value()
            }
        }
        return SearchHit(id: try requireField(id), score: try requireField(score))
    }
}
