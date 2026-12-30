import FoundationEssentials

enum Db {}

struct DbInsertInput: Encodable {
    let op = "insert"
    var database: String?
    var collection: String
    var id: String?
    var data: [String: JSONValue]
}

struct DbInsertResult: Decodable {
    var id: String
    var createdAt: String
    var updatedAt: String
    var data: [String: JSONValue]
}

extension Db {
    @discardableResult
    static func insert(_ input: DbInsertInput) throws -> DbInsertResult {
        try hostCall(ts_db, input, as: DbInsertResult.self).meta
    }
}

struct DbGetInput: Encodable {
    let op = "get"
    var database: String?
    var collection: String
    var id: String
    var select: [String]?
    var include: [JSONValue]?
}

typealias DbGetResult = DbInsertResult

extension Db {
    @discardableResult
    static func get(_ input: DbGetInput) throws -> DbGetResult? {
        try hostCall(ts_db, input, as: DbGetResult?.self).meta
    }
}

struct DbGetManyInput: Encodable {
    let op = "getMany"
    var database: String?
    var collection: String
    var ids: [String]
    var select: [String]?
    var include: [JSONValue]?
}

typealias DbGetManyResultItem = DbInsertResult

extension Db {
    @discardableResult
    static func getMany(_ input: DbGetManyInput) throws -> [DbGetManyResultItem?] {
        try hostCall(ts_db, input, as: [DbGetManyResultItem?].self).meta
    }
}

struct DbQueryInputSortItem: Encodable {
    var field: String
    var direction: String?
}

struct DbQueryInput: Encodable {
    let op = "query"
    var database: String?
    var collection: String
    var select: [String]?
    var include: [JSONValue]?
    var `where`: [String: JSONValue]?
    var sort: [DbQueryInputSortItem]?
    var limit: Int64?
    var offset: Int64?
    var cursor: String?
    var total: Bool?
    var includeTotal: Bool?
}

typealias DbQueryResultItemsItem = DbInsertResult

struct DbQueryResult: Decodable {
    var items: [DbQueryResultItemsItem]
    var total: Int64?
    var limit: Int64
    var offset: Int64
    var nextCursor: String?
}

extension Db {
    @discardableResult
    static func query(_ input: DbQueryInput) throws -> DbQueryResult {
        try hostCall(ts_db, input, as: DbQueryResult.self).meta
    }
}

struct DbSearchInput: Encodable {
    let op = "search"
    var database: String?
    var collection: String
    var query: String
    var select: [String]?
    var include: [JSONValue]?
    var `where`: [String: JSONValue]?
    var limit: Int64?
    var offset: Int64?
    var includeTotal: Bool?
}

typealias DbSearchResult = DbQueryResult

extension Db {
    @discardableResult
    static func search(_ input: DbSearchInput) throws -> DbSearchResult {
        try hostCall(ts_db, input, as: DbSearchResult.self).meta
    }
}

struct DbAggregateInputMetricsItem: Encodable {
    var function: String
    var field: String?
    var expr: [String: JSONValue]?
    var `as`: String
}

typealias DbAggregateInputSortItem = DbQueryInputSortItem

struct DbAggregateInput: Encodable {
    let op = "aggregate"
    var database: String?
    var collection: String
    var `where`: [String: JSONValue]?
    var groupBy: [JSONValue]?
    var metrics: [DbAggregateInputMetricsItem]?
    var explain: Bool?
    var numbers: String?
    var having: [String: JSONValue]?
    var sort: [DbAggregateInputSortItem]?
    var limit: Int64?
    var cursor: String?
}

struct DbAggregateResult: Decodable {
    var rows: [[String: JSONValue]]
    var plan: [String: JSONValue]?
    var nextCursor: String?
}

extension Db {
    @discardableResult
    static func aggregate(_ input: DbAggregateInput) throws -> DbAggregateResult {
        try hostCall(ts_db, input, as: DbAggregateResult.self).meta
    }
}

struct DbVectorSearchInput: Encodable {
    let op = "vectorSearch"
    var database: String?
    var collection: String
    var field: String
    var vector: [Double]
    var `where`: [String: JSONValue]?
    var limit: Int64?
}

struct DbVectorSearchResultItemsItem: Decodable {
    var id: String
    var score: Double
}

struct DbVectorSearchResult: Decodable {
    var items: [DbVectorSearchResultItemsItem]
}

extension Db {
    @discardableResult
    static func vectorSearch(_ input: DbVectorSearchInput) throws -> DbVectorSearchResult {
        try hostCall(ts_db, input, as: DbVectorSearchResult.self).meta
    }
}

struct DbUpdateInput: Encodable {
    let op = "update"
    var database: String?
    var collection: String
    var id: String
    var data: [String: JSONValue]
    var replace: Bool?
    var expectedUpdatedAt: String?
}

typealias DbUpdateResult = DbInsertResult

extension Db {
    @discardableResult
    static func update(_ input: DbUpdateInput) throws -> DbUpdateResult {
        try hostCall(ts_db, input, as: DbUpdateResult.self).meta
    }
}

struct DbUpsertInput: Encodable {
    let op = "upsert"
    var database: String?
    var collection: String
    var id: String
    var data: [String: JSONValue]
    var expectedUpdatedAt: String?
}

typealias DbUpsertResult = DbInsertResult

extension Db {
    @discardableResult
    static func upsert(_ input: DbUpsertInput) throws -> DbUpsertResult {
        try hostCall(ts_db, input, as: DbUpsertResult.self).meta
    }
}

struct DbDeleteInput: Encodable {
    let op = "delete"
    var database: String?
    var collection: String
    var id: String
    var expectedUpdatedAt: String?
}

struct DbDeleteResult: Decodable {
    var deleted: Bool
}

extension Db {
    @discardableResult
    static func delete(_ input: DbDeleteInput) throws -> DbDeleteResult {
        try hostCall(ts_db, input, as: DbDeleteResult.self).meta
    }
}

struct DbBulkInsertInput: Encodable {
    let op = "bulkInsert"
    var database: String?
    var collection: String
    var items: [[String: JSONValue]]
}

struct DbBulkInsertResult: Decodable {
    var count: Int64
    var ids: [String]
}

extension Db {
    @discardableResult
    static func bulkInsert(_ input: DbBulkInsertInput) throws -> DbBulkInsertResult {
        try hostCall(ts_db, input, as: DbBulkInsertResult.self).meta
    }
}

struct DbBulkUpdateInput: Encodable {
    let op = "bulkUpdate"
    var database: String?
    var collection: String
    var `where`: [String: JSONValue]
    var data: [String: JSONValue]
}

struct DbBulkUpdateResult: Decodable {
    var count: Int64
}

extension Db {
    @discardableResult
    static func bulkUpdate(_ input: DbBulkUpdateInput) throws -> DbBulkUpdateResult {
        try hostCall(ts_db, input, as: DbBulkUpdateResult.self).meta
    }
}

struct DbBulkDeleteInput: Encodable {
    let op = "bulkDelete"
    var database: String?
    var collection: String
    var `where`: [String: JSONValue]
}

typealias DbBulkDeleteResult = DbBulkUpdateResult

extension Db {
    @discardableResult
    static func bulkDelete(_ input: DbBulkDeleteInput) throws -> DbBulkDeleteResult {
        try hostCall(ts_db, input, as: DbBulkDeleteResult.self).meta
    }
}

struct DbTransactionInputOperationsItem: Encodable {
    var op: String
    var collection: String
    var id: String?
    var data: [String: JSONValue]?
    var expectedUpdatedAt: String?
    var ifUpdatedAt: String?
    var ifExists: Bool?
}

struct DbTransactionInput: Encodable {
    let op = "transaction"
    var database: String?
    var operations: [DbTransactionInputOperationsItem]
    var returnDocuments: Bool?
}

typealias DbTransactionResultResultsItemDocument = DbInsertResult

struct DbTransactionResultResultsItem: Decodable {
    var op: String
    var collection: String
    var id: String
    var missing: Bool?
    var updatedAt: String?
    var document: DbTransactionResultResultsItemDocument?
}

struct DbTransactionResult: Decodable {
    var results: [DbTransactionResultResultsItem]
}

extension Db {
    @discardableResult
    static func transaction(_ input: DbTransactionInput) throws -> DbTransactionResult {
        try hostCall(ts_db, input, as: DbTransactionResult.self).meta
    }
}

struct DbTenantInput: Encodable {
    let op = "tenant"
    var database: String?
    var externalId: String?
}

struct DbTenantResult: Decodable {
    var tenantId: String
    var externalId: String
    var database: String
}

extension Db {
    @discardableResult
    static func tenant(_ input: DbTenantInput = .init()) throws -> DbTenantResult {
        try hostCall(ts_db, input, as: DbTenantResult.self).meta
    }
}
