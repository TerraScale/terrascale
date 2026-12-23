import Foundation

public let terraScaleMaxGetManyIDs = 500

public struct CollectionHandle<T: Codable & Sendable>: Sendable {
    private let transport: TerraScaleTransport
    public let projectId: String?
    public let database: String
    public let name: String

    init(transport: TerraScaleTransport, projectId: String?, database: String, name: String) {
        self.transport = transport
        self.projectId = projectId
        self.database = database
        self.name = name
    }

    private func documentsPath() throws -> String {
        try buildScopedPath(projectId: projectId, segments: ["databases", database, "collections", name, "documents"])
    }

    private func queryPath() throws -> String {
        try buildScopedPath(projectId: projectId, segments: ["databases", database, "collections", name, "query"])
    }

    public func insert(_ data: T, options: RequestOptions? = nil) async throws -> StoredDocument<T> {
        let body = try encodeDocumentObject(data, label: "Document")
        return try await transport.sendJSON(
            method: "POST",
            path: try documentsPath(),
            bodyData: body,
            idempotent: false,
            options: options,
            as: StoredDocument<T>.self
        )
    }

    public func get(_ id: String, options: GetDocumentOptions? = nil) async throws -> StoredDocument<T> {
        var query: [(String, String)] = []
        if let include = options?.include, !include.isEmpty {
            query.append(("include", include.joined(separator: ",")))
        }
        if let select = options?.select, !select.isEmpty {
            query.append(("select", select.joined(separator: ",")))
        }
        return try await transport.sendJSON(
            method: "GET",
            path: try appendPathSegment(try documentsPath(), segment: id),
            query: query,
            idempotent: true,
            options: options?.request,
            as: StoredDocument<T>.self
        )
    }

    public func getMany(_ ids: [String], options: GetDocumentOptions? = nil) async throws -> [StoredDocument<T>?] {
        if ids.count > terraScaleMaxGetManyIDs || ids.contains(where: { $0.isEmpty }) {
            throw TerraScaleError(
                kind: .invalid,
                code: "validation_error",
                message: "getMany accepts up to \(terraScaleMaxGetManyIDs) non-empty document IDs."
            )
        }
        if ids.isEmpty {
            return []
        }
        let uniqueKeys = Array(Set(ids)).sorted()
        let includes = options?.include?.map { IncludeSpec(relation: $0) }
        let request = QueryRequest(
            where: Filter.in("id", uniqueKeys.map { .string($0) }),
            include: includes,
            select: options?.select,
            limit: uniqueKeys.count,
            includeTotal: false
        )
        let response = try await runQuery(request, options: options?.request)
        var byID: [String: StoredDocument<T>] = [:]
        byID.reserveCapacity(response.items.count)
        for item in response.items {
            byID[item.id] = item
        }
        return ids.map { byID[$0] }
    }

    public func update(
        _ id: String,
        patch: [String: JSONValue],
        options: UpdateDocumentOptions? = nil
    ) async throws -> StoredDocument<T> {
        let merged = try mergeUnsetPatch(patch, unset: options?.unset)
        let body = try encodeDocumentObject(merged, label: "Update patch")
        var query: [(String, String)] = []
        if let expected = options?.expectedUpdatedAt {
            query.append(("expectedUpdatedAt", expected))
        }
        return try await transport.sendJSON(
            method: "PATCH",
            path: try appendPathSegment(try documentsPath(), segment: id),
            query: query,
            bodyData: body,
            idempotent: false,
            options: options?.request,
            as: StoredDocument<T>.self
        )
    }

    public func upsert(
        _ id: String,
        data: T,
        options: WriteConditionOptions? = nil
    ) async throws -> StoredDocument<T> {
        let body = try encodeDocumentObject(data, label: "Document")
        var query: [(String, String)] = []
        if let expected = options?.expectedUpdatedAt {
            query.append(("expectedUpdatedAt", expected))
        }
        return try await transport.sendJSON(
            method: "PUT",
            path: try appendPathSegment(try documentsPath(), segment: id),
            query: query,
            bodyData: body,
            idempotent: options?.expectedUpdatedAt == nil,
            options: options?.request,
            as: StoredDocument<T>.self
        )
    }

    public func delete(_ id: String, options: WriteConditionOptions? = nil) async throws -> DeletedResponse {
        var query: [(String, String)] = []
        if let expected = options?.expectedUpdatedAt {
            query.append(("expectedUpdatedAt", expected))
        }
        return try await transport.sendJSON(
            method: "DELETE",
            path: try appendPathSegment(try documentsPath(), segment: id),
            query: query,
            idempotent: false,
            options: options?.request,
            as: DeletedResponse.self
        )
    }

    public func list(_ options: ListDocumentsOptions? = nil) async throws -> QueryResponse<T> {
        let request = QueryRequest(
            where: options?.where,
            sort: options?.sort,
            include: options?.include,
            select: options?.select,
            limit: options?.limit,
            offset: options?.offset,
            cursor: options?.cursor,
            includeTotal: options?.includeTotal
        )
        return try await runQuery(request, options: options?.request)
    }

    public func aggregate(options: AggregateOptions? = nil) async throws -> AggregateResponse {
        let body = try encodeJSON(AggregateRequest(options: options), label: "Aggregate request")
        let answer: AggregateResponse = try await transport.sendJSON(
            method: "POST",
            path: try buildScopedPath(
                projectId: projectId,
                segments: ["databases", database, "collections", name, "aggregate"]
            ),
            bodyData: body,
            idempotent: true,
            options: options?.request,
            as: AggregateResponse.self
        )
        return try checkAggregateAnswer(options, answer)
    }

    public func vectorSearch(
        field: String,
        vector: [Double],
        options: VectorSearchOptions? = nil
    ) async throws -> VectorSearchResponse {
        let body = try encodeJSON(
            try VectorSearchRequest(field: field, vector: vector, options: options),
            label: "Vector search request"
        )
        return try await transport.sendJSON(
            method: "POST",
            path: try buildScopedPath(
                projectId: projectId,
                segments: ["databases", database, "collections", name, "vector-search"]
            ),
            bodyData: body,
            idempotent: true,
            options: options?.request,
            as: VectorSearchResponse.self
        )
    }

    public func query() -> QueryBuilder<T> {
        let handle = self
        return QueryBuilder<T>(
            execute: { request, options in
                try await handle.runQuery(request, options: options)
            },
            watch: { request, options in
                handle.watchQuery(request, options: options)
            }
        )
    }

    public func watch(options: WatchOptions? = nil) -> AsyncThrowingStream<QuerySnapshot<T>, Error> {
        query().watch(options: options)
    }

    public func watchQuery(_ request: QueryRequest, options: WatchOptions? = nil) -> AsyncThrowingStream<QuerySnapshot<T>, Error> {
        watchQueryStream(
            transport: transport,
            projectId: projectId,
            database: database,
            collection: name,
            request: request,
            options: options,
            as: T.self
        )
    }

    public func runQuery(_ request: QueryRequest, options: RequestOptions? = nil) async throws -> QueryResponse<T> {
        if let params = tryBuildQueryGetParams(request) {
            return try await transport.sendJSON(
                method: "GET",
                path: try documentsPath(),
                query: params,
                idempotent: true,
                options: options,
                as: QueryResponse<T>.self
            )
        }
        let body = try encodeJSON(request, label: "Query request")
        return try await transport.sendJSON(
            method: "POST",
            path: try queryPath(),
            bodyData: body,
            idempotent: true,
            options: options,
            as: QueryResponse<T>.self
        )
    }
}

public func mergeUnsetPatch(_ patch: [String: JSONValue], unset: [String]?) throws -> [String: JSONValue] {
    let existing = patch["$unset"]
    if existing == nil && unset == nil {
        return patch
    }
    var current: [JSONValue] = []
    if let existing {
        guard case .array(let items) = existing else {
            throw TerraScaleError(
                kind: .invalid,
                code: "validation_error",
                message: "\"$unset\" must be an array of field names."
            )
        }
        current = items
    }
    let extra = unset ?? []
    if current.isEmpty && extra.isEmpty {
        return patch
    }
    var seen: Set<String> = []
    var ordered: [JSONValue] = []
    for item in current {
        guard case .string(let field) = item, !field.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            throw TerraScaleError(
                kind: .invalid,
                code: "validation_error",
                message: "\"$unset\" entries must be non-empty field name strings."
            )
        }
        if seen.insert(field).inserted {
            ordered.append(.string(field))
        }
    }
    for field in extra {
        if field.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            throw TerraScaleError(
                kind: .invalid,
                code: "validation_error",
                message: "\"$unset\" entries must be non-empty field name strings."
            )
        }
        if seen.insert(field).inserted {
            ordered.append(.string(field))
        }
    }
    var copy = patch
    copy["$unset"] = .array(ordered)
    return copy
}

private func encodeDocumentObject<E: Encodable>(_ value: E, label: String) throws -> Data {
    let data = try encodeJSON(value, label: label)
    let firstNonSpace = data.first { byte in
        byte != 0x20 && byte != 0x09 && byte != 0x0A && byte != 0x0D
    }
    guard firstNonSpace == 0x7B else {
        throw TerraScaleError(
            kind: .invalid,
            code: "invalid_document",
            message: "\(label) must be a JSON object."
        )
    }
    return data
}

private func encodeJSON<E: Encodable>(_ value: E, label: String) throws -> Data {
    do {
        return try JSONEncoder().encode(value)
    } catch {
        throw TerraScaleError(
            kind: .invalid,
            code: "invalid_document",
            message: "Failed to encode \(label): \(error.localizedDescription)"
        )
    }
}
