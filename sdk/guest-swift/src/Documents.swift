import FoundationEssentials

struct Document<T: Codable>: Codable {
    let id: String
    let createdAt: String
    let updatedAt: String
    let data: T
}

struct Page<T: Codable>: Codable {
    let items: [Document<T>]
    let nextCursor: String?
    let total: Int64?
}

struct Filter: Encodable {
    enum Operator: String, Encodable {
        case eq = "Eq", neq = "Neq", gt = "Gt", gte = "Gte", lt = "Lt", lte = "Lte"
        case contains = "Contains", startsWith = "StartsWith", endsWith = "EndsWith"
        case oneOf = "In", notIn = "NotIn", exists = "Exists", isNull = "IsNull"
        case and = "And", or = "Or", not = "Not"
    }
    let op: Operator
    var field: String?
    var value: JSONValue?
    var children: [Filter]?

    static func compare<T: Encodable>(_ field: String, _ op: Operator, _ value: T) throws -> Self {
        try Self(op: op, field: field, value: .encode(value))
    }

    static func eq<T: Encodable>(_ field: String, _ value: T) throws -> Self {
        try compare(field, .eq, value)
    }

    static func and(_ filters: Filter...) -> Self { Self(op: .and, children: filters) }
    static func or(_ filters: Filter...) -> Self { Self(op: .or, children: filters) }
}

func object<T: Encodable>(_ value: T) throws -> [String: JSONValue] {
    try JSONDecoder().decode([String: JSONValue].self, from: JSONEncoder().encode(value))
}

struct Documents<T: Codable> {
    let database: String
    let collection: String

    init(_ collection: String, database: String = "main") {
        self.database = database
        self.collection = collection
    }

    private func run<I: Encodable, R: Decodable>(_ input: I) throws -> R {
        try hostCall(ts_db, input, as: R.self).meta
    }

    func get(_ id: String) throws -> Document<T>? {
        try run(DbGetInput(database: database, collection: collection, id: id))
    }

    func getMany(_ ids: [String]) throws -> [Document<T>?] {
        try run(DbGetManyInput(database: database, collection: collection, ids: ids))
    }

    func query(where filter: Filter? = nil, sort: [DbQueryInputSortItem]? = nil, limit: Int64? = nil, cursor: String? = nil, total: Bool = false) throws -> Page<T> {
        try run(DbQueryInput(database: database, collection: collection, where: filter.map(object), sort: sort, limit: limit, cursor: cursor, total: total))
    }

    func search(_ query: String, where filter: Filter? = nil, limit: Int64? = nil) throws -> Page<T> {
        try run(DbSearchInput(database: database, collection: collection, query: query, where: filter.map(object), limit: limit))
    }

    func insert(_ data: T, id: String? = nil) throws -> Document<T> {
        try run(DbInsertInput(database: database, collection: collection, id: id, data: object(data)))
    }

    func update<Patch: Encodable>(_ id: String, patch: Patch, expectedUpdatedAt: String? = nil) throws -> Document<T> {
        try run(DbUpdateInput(database: database, collection: collection, id: id, data: object(patch), expectedUpdatedAt: expectedUpdatedAt))
    }

    func upsert(_ id: String, data: T, expectedUpdatedAt: String? = nil) throws -> Document<T> {
        try run(DbUpsertInput(database: database, collection: collection, id: id, data: object(data), expectedUpdatedAt: expectedUpdatedAt))
    }

    func delete(_ id: String, expectedUpdatedAt: String? = nil) throws -> Bool {
        try Db.delete(.init(database: database, collection: collection, id: id, expectedUpdatedAt: expectedUpdatedAt)).deleted
    }

    func bulkInsert(_ items: [T]) throws -> DbBulkInsertResult {
        try Db.bulkInsert(.init(database: database, collection: collection, items: items.map(object)))
    }

    func bulkUpdate<Patch: Encodable>(where filter: Filter, patch: Patch) throws -> Int64 {
        try Db.bulkUpdate(.init(database: database, collection: collection, where: object(filter), data: object(patch))).count
    }

    func bulkDelete(where filter: Filter) throws -> Int64 {
        try Db.bulkDelete(.init(database: database, collection: collection, where: object(filter))).count
    }

    func vectorSearch(_ field: String, vector: [Double], where filter: Filter? = nil, limit: Int64? = nil) throws -> DbVectorSearchResult {
        try Db.vectorSearch(.init(database: database, collection: collection, field: field, vector: vector, where: filter.map(object), limit: limit))
    }
}
