import Foundation

public let terraScaleMaxGetManyIDs = 500

private func isDocumentName(_ value: String) -> Bool {
    (1...128).contains(value.utf8.count) && value.utf8.allSatisfy { byte in
        (65...90).contains(byte) || (97...122).contains(byte) || (48...57).contains(byte) || byte == 45 || byte == 95
    }
}

private struct CollectionPaths: Sendable {
    let base: String
    let collection: String

    init(projectId: String?, database: String, name: String) throws {
        base = try buildScopedPath(projectId: projectId, segments: ["databases", database])
        collection = "\(base)/collections/\(try encodePathSegment(name))"
    }

    var docsPath: String { collection + "/documents" }
    var queryPath: String { collection + "/query" }
    var aggPath: String { collection + "/aggregate" }
    var vectorSearchPath: String { collection + "/vector-search" }
    var searchPath: String { collection + "/search" }
    var livePath: String { base + "/live" }
}

public struct CollectionHandle<T: Codable & Sendable>: Sendable {
    private let transport: TerraScaleTransport
    public let projectId: String?
    public let database: String
    public let name: String
    private let pathsResult: Result<CollectionPaths, TerraScaleError>

    init(transport: TerraScaleTransport, projectId: String?, database: String, name: String) {
        self.transport = transport
        self.projectId = projectId
        self.database = database
        self.name = name
        do {
            self.pathsResult = .success(try CollectionPaths(projectId: projectId, database: database, name: name))
        } catch let error as TerraScaleError {
            self.pathsResult = .failure(error)
        } catch {
            self.pathsResult = .failure(
                TerraScaleError(kind: .invalid, code: "validation_error", message: error.localizedDescription)
            )
        }
    }

    private func requirePaths() throws -> CollectionPaths {
        try pathsResult.get()
    }

    private func documentPath(_ id: String) throws -> String {
        let paths = try requirePaths()
        let encoded = try encodePathSegment(id)
        var out = ""
        out.reserveCapacity(paths.collection.utf8.count + 11 + encoded.utf8.count)
        out.append(paths.collection)
        out.append("/documents/")
        out.append(encoded)
        return out
    }

    public func insert(_ data: T, options: RequestOptions? = nil) async throws -> StoredDocument<T> {
        let body = try encodeDocumentObject(data, label: "Document")
        return try await transport.sendJSON(
            method: "POST",
            path: try requirePaths().docsPath,
            bodyData: body,
            idempotent: false,
            options: options,
            as: StoredDocument<T>.self
        )
    }

    public func get(_ id: String, options: GetDocumentOptions? = nil) async throws -> StoredDocument<T> {
        var query: [(String, String)] = []
        if let options {
            if let include = options.include, !include.isEmpty {
                query.reserveCapacity(options.select?.isEmpty == false ? 2 : 1)
                query.append(("include", include.joined(separator: ",")))
            }
            if let select = options.select, !select.isEmpty {
                query.append(("select", select.joined(separator: ",")))
            }
        }
        return try await transport.sendJSON(
            method: "GET",
            path: try documentPath(id),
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
        let uniqueKeys: [String]
        if ids.count == 1 {
            uniqueKeys = ids
        } else {
            uniqueKeys = Array(Set(ids)).sorted()
        }
        let select = options?.select ?? []
        if uniqueKeys.count == 1, let id = uniqueKeys.first, isDocumentName(id),
           options?.include?.isEmpty ?? true, select.count <= 8, select.allSatisfy(isDocumentName) {
            let document: StoredDocument<T>?
            do {
                document = try await get(id, options: options)
            } catch let error as TerraScaleError where error.status == 404 && error.code == "document_not_found" {
                document = nil
            }
            return Array(repeating: document, count: ids.count)
        }
        var keyValues: [JSONValue] = []
        keyValues.reserveCapacity(uniqueKeys.count)
        for key in uniqueKeys {
            keyValues.append(.string(key))
        }
        let includes: [IncludeSpec]?
        if let rawIncludes = options?.include, !rawIncludes.isEmpty {
            var built: [IncludeSpec] = []
            built.reserveCapacity(rawIncludes.count)
            for relation in rawIncludes {
                built.append(IncludeSpec(relation: relation))
            }
            includes = built
        } else {
            includes = nil
        }
        let request = QueryRequest(
            where: Filter.in("id", keyValues),
            include: includes,
            select: options?.select,
            limit: uniqueKeys.count,
            includeTotal: false
        )
        let response = try await runQuery(request, options: options?.request)
        var byID = Dictionary<String, StoredDocument<T>>(minimumCapacity: response.items.count)
        for item in response.items {
            byID[item.id] = item
        }
        var result: [StoredDocument<T>?] = []
        result.reserveCapacity(ids.count)
        for id in ids {
            result.append(byID[id])
        }
        return result
    }

    public func update(
        _ id: String,
        patch: [String: JSONValue],
        options: UpdateDocumentOptions? = nil
    ) async throws -> StoredDocument<T> {
        let merged = try mergeUnsetPatch(patch, unset: options?.unset)
        let body = try encodeDocumentObject(merged, label: "Update patch")
        let query: [(String, String)] = options?.expectedUpdatedAt.map { [("expectedUpdatedAt", $0)] } ?? []
        return try await transport.sendJSON(
            method: "PATCH",
            path: try documentPath(id),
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
        let expected = options?.expectedUpdatedAt
        let query: [(String, String)] = expected.map { [("expectedUpdatedAt", $0)] } ?? []
        return try await transport.sendJSON(
            method: "PUT",
            path: try documentPath(id),
            query: query,
            bodyData: body,
            idempotent: expected == nil,
            options: options?.request,
            as: StoredDocument<T>.self
        )
    }

    public func delete(_ id: String, options: WriteConditionOptions? = nil) async throws -> DeletedResponse {
        let query: [(String, String)] = options?.expectedUpdatedAt.map { [("expectedUpdatedAt", $0)] } ?? []
        return try await transport.sendJSON(
            method: "DELETE",
            path: try documentPath(id),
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
            path: try requirePaths().aggPath,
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
            path: try requirePaths().vectorSearchPath,
            bodyData: body,
            idempotent: true,
            options: options?.request,
            as: VectorSearchResponse.self
        )
    }

    public func search(_ query: String, options: SearchOptions? = nil) async throws -> QueryResponse<T> {
        try await runSearch(try SearchCall(query: query, options: options), as: QueryResponse<T>.self)
    }

    public func searchIds(_ query: String, options: SearchIdsOptions? = nil) async throws -> SearchHits {
        try await runSearch(try SearchCall(query: query, idsOptions: options), as: SearchHits.self)
    }

    private func runSearch<R: Decodable & Sendable>(_ call: SearchCall, as type: R.Type) async throws -> R {
        let params = call.queryParams()
        return try await transport.sendJSON(
            method: params == nil ? "POST" : "GET",
            path: try requirePaths().searchPath,
            query: params ?? [],
            bodyData: params == nil ? try call.body() : nil,
            idempotent: true,
            options: call.options.request,
            as: type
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
        let precomputedPath = try? requirePaths().livePath
        return watchQueryStream(
            transport: transport,
            projectId: projectId,
            database: database,
            collection: name,
            request: request,
            options: options,
            precomputedPath: precomputedPath,
            as: T.self
        )
    }

    public func runQuery(_ request: QueryRequest, options: RequestOptions? = nil) async throws -> QueryResponse<T> {
        let paths = try requirePaths()
        if let params = tryBuildQueryGetParams(request) {
            return try await transport.sendJSON(
                method: "GET",
                path: paths.docsPath,
                query: params,
                idempotent: true,
                options: options,
                as: QueryResponse<T>.self
            )
        }
        let body = try encodeQueryBody(request) ?? encodeJSON(request, label: "Query request")
        return try await transport.sendJSON(
            method: "POST",
            path: paths.queryPath,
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
    let total = current.count + extra.count
    var seen = Set<String>(minimumCapacity: total)
    var ordered: [JSONValue] = []
    ordered.reserveCapacity(total)
    for item in current {
        guard case .string(let field) = item, !isBlankString(field) else {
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
        if isBlankString(field) {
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

func encodeDocumentObject<E: Encodable>(_ value: E, label: String) throws -> Data {
    if E.self == [String: JSONValue].self, let map = value as? [String: JSONValue] {
        var out: [UInt8] = []
        out.reserveCapacity(256)
        if appendJSONObject(map, to: &out) {
            return Data(out)
        }
    }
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
