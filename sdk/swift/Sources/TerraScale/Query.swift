import Foundation

public let terraScaleMaxGetQueryLength = 2048
private let defaultQueryLimit = 50

public struct IncludeSpec: Sendable, Equatable, Codable {
    public let relation: String
    public let `as`: String?
    public let `where`: FilterNode?
    public let sort: [SortSpec]?
    public let limit: Int?
    public let include: [IncludeSpec]?

    public init(
        relation: String,
        as alias: String? = nil,
        where filter: FilterNode? = nil,
        sort: [SortSpec]? = nil,
        limit: Int? = nil,
        include: [IncludeSpec]? = nil
    ) {
        self.relation = relation
        self.as = alias
        self.where = filter
        self.sort = sort
        self.limit = limit
        self.include = include
    }

    private enum CodingKeys: String, CodingKey {
        case relation
        case `as`
        case `where`
        case sort
        case limit
        case include
    }
}

public struct QueryRequest: Sendable, Equatable, Codable {
    public let `where`: FilterNode?
    public let sort: [SortSpec]?
    public let include: [IncludeSpec]?
    public let select: [String]?
    public let limit: Int?
    public let offset: Int?
    public let cursor: String?
    public let includeTotal: Bool?
    public let computed: [ComputedField]?

    public init(
        where filter: FilterNode? = nil,
        sort: [SortSpec]? = nil,
        include: [IncludeSpec]? = nil,
        select: [String]? = nil,
        limit: Int? = nil,
        offset: Int? = nil,
        cursor: String? = nil,
        includeTotal: Bool? = nil,
        computed: [ComputedField]? = nil
    ) {
        self.where = filter
        self.sort = sort?.isEmpty == true ? nil : sort
        self.include = include?.isEmpty == true ? nil : include
        self.select = select?.isEmpty == true ? nil : select
        self.limit = limit
        self.offset = offset
        self.cursor = cursor?.isEmpty == true ? nil : cursor
        self.includeTotal = includeTotal
        self.computed = computed?.isEmpty == true ? nil : computed
    }

    private enum CodingKeys: String, CodingKey {
        case `where`
        case sort
        case include
        case select
        case limit
        case offset
        case cursor
        case includeTotal
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        let entries = try container.decodeIfPresent([JSONValue].self, forKey: .select)
        var fields: [String] = []
        var computedFields: [ComputedField] = []
        for entry in entries ?? [] {
            if let name = entry.stringValue {
                fields.append(name)
            } else {
                let data = try JSONEncoder().encode(entry)
                computedFields.append(try JSONDecoder().decode(ComputedField.self, from: data))
            }
        }
        self.init(
            where: try container.decodeIfPresent(FilterNode.self, forKey: .where),
            sort: try container.decodeIfPresent([SortSpec].self, forKey: .sort),
            include: try container.decodeIfPresent([IncludeSpec].self, forKey: .include),
            select: entries == nil ? nil : fields,
            limit: try container.decodeIfPresent(Int.self, forKey: .limit),
            offset: try container.decodeIfPresent(Int.self, forKey: .offset),
            cursor: try container.decodeIfPresent(String.self, forKey: .cursor),
            includeTotal: try container.decodeIfPresent(Bool.self, forKey: .includeTotal),
            computed: computedFields
        )
    }

    public func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        try container.encodeIfPresent(self.where, forKey: .where)
        try container.encodeIfPresent(sort, forKey: .sort)
        try container.encodeIfPresent(include, forKey: .include)
        if select != nil || computed != nil {
            let entries = (select ?? []).map { JSONValue.string($0) } + (computed ?? []).map { $0.toJSONValue() }
            try container.encode(entries, forKey: .select)
        }
        try container.encodeIfPresent(limit, forKey: .limit)
        try container.encodeIfPresent(offset, forKey: .offset)
        try container.encodeIfPresent(cursor, forKey: .cursor)
        try container.encodeIfPresent(includeTotal, forKey: .includeTotal)
    }
}

public struct ListDocumentsOptions: Sendable, Equatable {
    public let `where`: FilterNode?
    public let sort: [SortSpec]?
    public let include: [IncludeSpec]?
    public let select: [String]?
    public let limit: Int?
    public let offset: Int?
    public let cursor: String?
    public let includeTotal: Bool?
    public let request: RequestOptions?

    public init(
        where filter: FilterNode? = nil,
        sort: [SortSpec]? = nil,
        include: [IncludeSpec]? = nil,
        select: [String]? = nil,
        limit: Int? = nil,
        offset: Int? = nil,
        cursor: String? = nil,
        includeTotal: Bool? = nil,
        request: RequestOptions? = nil
    ) {
        self.where = filter
        self.sort = sort
        self.include = include
        self.select = select
        self.limit = limit
        self.offset = offset
        self.cursor = cursor
        self.includeTotal = includeTotal
        self.request = request
    }
}

public struct QueryBuilder<T: Codable & Sendable>: Sendable {
    public typealias Executor = @Sendable (QueryRequest, RequestOptions?) async throws -> QueryResponse<T>
    public typealias Watcher = @Sendable (QueryRequest, WatchOptions?) -> AsyncThrowingStream<QuerySnapshot<T>, Error>

    private let execute: Executor
    private let watcher: Watcher?
    private let filter: FilterNode?
    private let sorts: [SortSpec]
    private let includes: [IncludeSpec]
    private let selectedFields: [String]?
    private let limitValue: Int?
    private let offsetValue: Int?
    private let cursorValue: String?
    private let includeTotalValue: Bool?
    private let computedFields: [ComputedField]

    init(
        execute: @escaping Executor,
        watch watcher: Watcher? = nil,
        filter: FilterNode? = nil,
        sorts: [SortSpec] = [],
        includes: [IncludeSpec] = [],
        selectedFields: [String]? = nil,
        limitValue: Int? = nil,
        offsetValue: Int? = nil,
        cursorValue: String? = nil,
        includeTotalValue: Bool? = nil,
        computedFields: [ComputedField] = []
    ) {
        self.execute = execute
        self.watcher = watcher
        self.filter = filter
        self.sorts = sorts
        self.includes = includes
        self.selectedFields = selectedFields
        self.limitValue = limitValue
        self.offsetValue = offsetValue
        self.cursorValue = cursorValue
        self.includeTotalValue = includeTotalValue
        self.computedFields = computedFields
    }

    public func `where`(_ node: FilterNode) -> QueryBuilder<T> {
        copy(filter: combineFilters(.and, left: filter, right: node))
    }

    public func and(_ node: FilterNode) -> QueryBuilder<T> {
        copy(filter: combineFilters(.and, left: filter, right: node))
    }

    public func or(_ node: FilterNode) -> QueryBuilder<T> {
        copy(filter: combineFilters(.or, left: filter, right: node))
    }

    public func not(_ node: FilterNode) -> QueryBuilder<T> {
        copy(filter: combineFilters(.and, left: filter, right: Filter.not(node)))
    }

    public func whereEq(_ field: String, _ value: JSONValue) -> QueryBuilder<T> {
        self.where(Filter.eq(field, value))
    }

    public func whereNeq(_ field: String, _ value: JSONValue) -> QueryBuilder<T> {
        self.where(Filter.neq(field, value))
    }

    public func whereGt(_ field: String, _ value: JSONValue) -> QueryBuilder<T> {
        self.where(Filter.gt(field, value))
    }

    public func whereGte(_ field: String, _ value: JSONValue) -> QueryBuilder<T> {
        self.where(Filter.gte(field, value))
    }

    public func whereLt(_ field: String, _ value: JSONValue) -> QueryBuilder<T> {
        self.where(Filter.lt(field, value))
    }

    public func whereLte(_ field: String, _ value: JSONValue) -> QueryBuilder<T> {
        self.where(Filter.lte(field, value))
    }

    public func whereIn(_ field: String, _ values: [JSONValue]) -> QueryBuilder<T> {
        self.where(Filter.in(field, values))
    }

    public func whereNotIn(_ field: String, _ values: [JSONValue]) -> QueryBuilder<T> {
        self.where(Filter.notIn(field, values))
    }

    public func whereContains(_ field: String, _ value: String) -> QueryBuilder<T> {
        self.where(Filter.contains(field, value))
    }

    public func whereIContains(_ field: String, _ value: String) -> QueryBuilder<T> {
        self.where(Filter.iContains(field, value))
    }

    public func whereStartsWith(_ field: String, _ value: String) -> QueryBuilder<T> {
        self.where(Filter.startsWith(field, value))
    }

    public func whereEndsWith(_ field: String, _ value: String) -> QueryBuilder<T> {
        self.where(Filter.endsWith(field, value))
    }

    public func whereArrayContains(_ field: String, _ value: JSONValue) -> QueryBuilder<T> {
        self.where(Filter.arrayContains(field, value))
    }

    public func whereIsNull(_ field: String) -> QueryBuilder<T> {
        self.where(Filter.isNull(field))
    }

    public func whereIsNotNull(_ field: String) -> QueryBuilder<T> {
        self.where(Filter.isNotNull(field))
    }

    public func whereExists(_ field: String, present: Bool = true) -> QueryBuilder<T> {
        self.where(Filter.exists(field, present: present))
    }

    public func whereRelation(_ relation: String, where node: FilterNode? = nil) -> QueryBuilder<T> {
        self.where(Filter.relation(relation, where: node))
    }

    public func sort(_ field: String, direction: SortDirection = .asc) -> QueryBuilder<T> {
        copy(sorts: sorts + [SortSpec(field: field, direction: direction)])
    }

    public func sort(_ expr: Expr, direction: SortDirection = .asc) -> QueryBuilder<T> {
        copy(sorts: sorts + [SortSpec(expr: expr, direction: direction)])
    }

    public func whereExpression(_ condition: Expr) -> QueryBuilder<T> {
        self.where(Filter.expression(condition))
    }

    public func include(
        _ relation: String,
        as alias: String? = nil,
        where node: FilterNode? = nil,
        sort: [SortSpec]? = nil,
        limit: Int? = nil,
        include nested: [IncludeSpec]? = nil
    ) -> QueryBuilder<T> {
        includeSpec(
            IncludeSpec(
                relation: relation,
                as: alias,
                where: node,
                sort: sort,
                limit: limit,
                include: nested
            )
        )
    }

    public func includeSpec(_ spec: IncludeSpec) -> QueryBuilder<T> {
        copy(includes: includes + [spec])
    }

    public func select(_ fields: [String]) -> QueryBuilder<T> {
        copy(selectedFields: fields)
    }

    public func select(as alias: String, _ expr: Expr) -> QueryBuilder<T> {
        copy(computedFields: computedFields + [ComputedField(as: alias, expr: expr)])
    }

    public func limit(_ value: Int) -> QueryBuilder<T> {
        copy(limitValue: value)
    }

    public func offset(_ value: Int) -> QueryBuilder<T> {
        copy(offsetValue: value)
    }

    public func cursor(_ value: String?) -> QueryBuilder<T> {
        copy(cursorValue: value?.isEmpty == true ? nil : value, setCursor: true)
    }

    public func includeTotal(_ value: Bool = true) -> QueryBuilder<T> {
        copy(includeTotalValue: value)
    }

    public func toRequest() -> QueryRequest {
        QueryRequest(
            where: filter,
            sort: sorts.isEmpty ? nil : sorts,
            include: includes.isEmpty ? nil : includes,
            select: selectedFields,
            limit: limitValue,
            offset: offsetValue,
            cursor: cursorValue,
            includeTotal: includeTotalValue,
            computed: computedFields.isEmpty ? nil : computedFields
        )
    }

    public func run(options: RequestOptions? = nil) async throws -> QueryResponse<T> {
        try await execute(toRequest(), options)
    }

    public func watch(options: WatchOptions? = nil) -> AsyncThrowingStream<QuerySnapshot<T>, Error> {
        guard let watcher else {
            return AsyncThrowingStream { continuation in
                continuation.finish(
                    throwing: TerraScaleError(
                        kind: .invalid,
                        code: "invalid_request",
                        message: "This query cannot be watched because it is not bound to a collection."
                    )
                )
            }
        }
        return watcher(toRequest(), options)
    }

    public func first(options: RequestOptions? = nil) async throws -> StoredDocument<T>? {
        let response = try await copy(limitValue: 1, includeTotalValue: false).run(options: options)
        return response.items.first
    }

    private func copy(
        filter: FilterNode? = nil,
        sorts: [SortSpec]? = nil,
        includes: [IncludeSpec]? = nil,
        selectedFields: [String]? = nil,
        limitValue: Int? = nil,
        offsetValue: Int? = nil,
        cursorValue: String? = nil,
        setCursor: Bool = false,
        includeTotalValue: Bool? = nil,
        computedFields: [ComputedField]? = nil
    ) -> QueryBuilder<T> {
        QueryBuilder<T>(
            execute: execute,
            watch: watcher,
            filter: filter ?? self.filter,
            sorts: sorts ?? self.sorts,
            includes: includes ?? self.includes,
            selectedFields: selectedFields ?? self.selectedFields,
            limitValue: limitValue ?? self.limitValue,
            offsetValue: offsetValue ?? self.offsetValue,
            cursorValue: setCursor ? cursorValue : self.cursorValue,
            includeTotalValue: includeTotalValue ?? self.includeTotalValue,
            computedFields: computedFields ?? self.computedFields
        )
    }
}

func tryBuildQueryGetParams(_ request: QueryRequest) -> [(String, String)]? {
    if request.computed != nil || request.sort?.contains(where: { $0.expr != nil }) == true {
        return nil
    }
    guard let includeParam = encodeSimpleIncludes(request.include) else {
        return nil
    }
    guard let sortParam = encodeSimpleSorts(request.sort) else {
        return nil
    }
    guard let selectParam = encodeSimpleSelect(request.select) else {
        return nil
    }
    var whereParam: String?
    if let filter = request.where {
        guard let canonical = filter.toJSONValue().canonicalJSONString() else {
            return nil
        }
        whereParam = canonical
    }
    var params: [(String, String)] = []
    if let cursor = request.cursor, !cursor.isEmpty {
        params.append(("cursor", cursor))
    }
    if let includeParam {
        params.append(("include", includeParam))
    }
    if request.includeTotal == false {
        params.append(("includeTotal", "false"))
    }
    if let limit = request.limit, limit != defaultQueryLimit {
        params.append(("limit", String(limit)))
    }
    if let offset = request.offset, offset != 0 {
        params.append(("offset", String(offset)))
    }
    if let selectParam {
        params.append(("select", selectParam))
    }
    if let sortParam {
        params.append(("sort", sortParam))
    }
    if let whereParam {
        params.append(("where", whereParam))
    }
    let encoded = encodeQueryString(params)
    if !encoded.isEmpty && encoded.count - 1 > terraScaleMaxGetQueryLength {
        return nil
    }
    return params
}

private func isSimpleToken(_ value: String) -> Bool {
    !value.isEmpty && value.trimmingCharacters(in: .whitespacesAndNewlines) == value && !value.contains(",")
}

private func encodeSimpleIncludes(_ includes: [IncludeSpec]?) -> String?? {
    guard let includes, !includes.isEmpty else {
        return .some(nil)
    }
    var names: [String] = []
    names.reserveCapacity(includes.count)
    for spec in includes {
        if spec.as != nil
            || spec.where != nil
            || (spec.sort?.isEmpty == false)
            || spec.limit != nil
            || (spec.include?.isEmpty == false)
            || !isSimpleToken(spec.relation) {
            return nil
        }
        names.append(spec.relation)
    }
    return .some(names.joined(separator: ","))
}

private func encodeSimpleSorts(_ sorts: [SortSpec]?) -> String?? {
    guard let sorts, !sorts.isEmpty else {
        return .some(nil)
    }
    var entries: [String] = []
    entries.reserveCapacity(sorts.count)
    for spec in sorts {
        if !isSimpleToken(spec.field) || spec.field.hasPrefix("-") || spec.field.hasPrefix("+") {
            return nil
        }
        entries.append(spec.direction == .desc ? "-\(spec.field)" : spec.field)
    }
    return .some(entries.joined(separator: ","))
}

private func encodeSimpleSelect(_ select: [String]?) -> String?? {
    guard let select, !select.isEmpty else {
        return .some(nil)
    }
    for field in select {
        if !isSimpleToken(field) {
            return nil
        }
    }
    return .some(select.joined(separator: ","))
}
