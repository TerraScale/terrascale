import Foundation

func filesBaseURL(_ base: String) -> String {
    guard var url = URLComponents(string: base), let host = url.host?.lowercased(),
          host == "terrascale.tech" || host == "www.terrascale.tech" else { return base }
    url.host = "files.terrascale.tech"
    return url.string ?? base
}

public struct TenantInfo: Decodable, Sendable {
    public let id: String
    public let projectId: String
    public let type: String
    public let externalId: String
    public let displayName: String
    public let attributes: [String: String]
    public let createdAt: String
    public let databaseCount: Int?
}

private struct TenantRequest: Encodable {
    let type: String
    let externalId: String
    let displayName: String
    let attributes: [String: String]?
}

public struct BucketInfo: Decodable, Sendable {
    public let id: String
    public let projectId: String
    public let name: String
    public let createdAt: String
}

public struct ObjectInfo: Decodable, Sendable {
    public let id: String
    public let bucketId: String
    public let key: String
    public let contentType: String
    public let sizeBytes: Int64
    public let sha256: String
    public let updatedAt: String
}

public struct DownloadedObject: Decodable, Sendable {
    public let key: String
    public let body: Data
    public let status: Int
    public let headers: [String: String]
    public var partial: Bool { status == 206 }
    public var notModified: Bool { status == 304 }
    public var contentType: String { headers["content-type"] ?? "application/octet-stream" }
    public var contentLength: Int64? { headers["content-length"].flatMap { Int64($0) } }
    public var contentRange: String? { headers["content-range"] }
    public var etag: String? { headers["etag"] }
    public var lastModified: String? { headers["last-modified"] }
    public var sha256: String? { headers["x-terrascale-sha256"] }
}

public struct FilesPage<Item: Decodable & Sendable>: Decodable, Sendable {
    public let items: [Item]
    public let nextCursor: String?
}

public struct FilesClient: Sendable {
    let transport: TerraScaleTransport
    public let projectId: String?
    public let tenantId: String?

    public func forTenant(_ tenantId: String) -> FilesClient {
        FilesClient(transport: transport, projectId: projectId, tenantId: tenantId)
    }

    private func validateName(_ name: String) throws {
        guard !isBlankString(name), !name.contains("/"), pathSegmentProblem(name) == nil else {
            throw TerraScaleError(kind: .invalid, code: "validation_error", message: "Invalid project or bucket name.")
        }
    }

    private func scoped(_ segments: [String]) throws -> String {
        if let projectId { try validateName(projectId) }
        return try buildScopedPath(projectId: projectId, segments: segments)
    }

    private func path(_ bucket: String? = nil, objects: Bool = false, key: String? = nil) throws -> String {
        var segments: [String] = []
        if let tenantId {
            guard tenantId.utf8.count == 32, tenantId.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }) else {
                throw TerraScaleError(kind: .invalid, code: "validation_error", message: "Expected a 32-character lowercase hexadecimal tenant ID.")
            }
            segments += ["tenants", tenantId]
        }
        segments.append("buckets")
        if let bucket {
            try validateName(bucket)
            segments.append(bucket)
        }
        if objects || key != nil { segments.append("objects") }
        if let key {
            guard !isBlankString(key) else {
                throw TerraScaleError(kind: .invalid, code: "validation_error", message: "Object key is required.")
            }
            segments += key.components(separatedBy: "/")
        }
        return try scoped(segments)
    }

    public func ensureTenant(
        type: String, externalId: String, displayName: String, attributes: [String: String]? = nil,
        options: RequestOptions? = nil
    ) async throws -> TenantInfo {
        guard !isBlankString(type), !isBlankString(externalId), !isBlankString(displayName) else {
            throw TerraScaleError(kind: .invalid, code: "validation_error", message: "Tenant type, external ID and display name are required.")
        }
        let request = TenantRequest(type: type, externalId: externalId, displayName: displayName, attributes: attributes)
        return try await transport.sendJSON(
            method: "POST", path: scoped(["tenants"]), bodyData: JSONEncoder().encode(request),
            idempotent: true, options: options
        )
    }

    public func createBucket(_ name: String, options: RequestOptions? = nil) async throws -> BucketInfo {
        try validateName(name)
        return try await transport.sendJSON(
            method: "POST", path: path(), bodyData: JSONEncoder().encode(["name": name]), options: options, files: true
        )
    }

    private func query(_ limit: Int?, _ cursor: String?, _ prefix: String? = nil) -> [(String, String)] {
        var result: [(String, String)] = []
        if let limit { result.append(("limit", String(limit))) }
        if let cursor, !cursor.isEmpty { result.append(("cursor", cursor)) }
        if let prefix, !prefix.isEmpty { result.append(("prefix", prefix)) }
        return result
    }

    public func listBucketsPage(
        limit: Int? = nil, cursor: String? = nil, options: RequestOptions? = nil
    ) async throws -> FilesPage<BucketInfo> {
        try await transport.sendJSON(method: "GET", path: path(), query: query(limit, cursor), options: options, files: true)
    }

    public func listBuckets(
        limit: Int? = nil, cursor: String? = nil, options: RequestOptions? = nil
    ) async throws -> [BucketInfo] {
        try await listBucketsPage(limit: limit, cursor: cursor, options: options).items
    }

    public func deleteBucket(_ name: String, options: RequestOptions? = nil) async throws -> DeletedResponse {
        try await transport.sendJSON(method: "DELETE", path: path(name), idempotent: true, options: options, files: true)
    }

    public func listObjectsPage(
        _ bucket: String, prefix: String? = nil, limit: Int? = nil, cursor: String? = nil, options: RequestOptions? = nil
    ) async throws -> FilesPage<ObjectInfo> {
        try await transport.sendJSON(
            method: "GET", path: path(bucket, objects: true), query: query(limit, cursor, prefix), options: options, files: true
        )
    }

    public func listObjects(
        _ bucket: String, prefix: String? = nil, limit: Int? = nil, cursor: String? = nil, options: RequestOptions? = nil
    ) async throws -> [ObjectInfo] {
        try await listObjectsPage(bucket, prefix: prefix, limit: limit, cursor: cursor, options: options).items
    }

    public func putObject(
        _ bucket: String, key: String, body: Data, contentType: String = "application/octet-stream",
        ifNoneMatch: String? = nil, ifMatch: String? = nil, options: RequestOptions? = nil
    ) async throws -> ObjectInfo {
        var extra = ["Content-Type": contentType]
        extra["If-None-Match"] = ifNoneMatch
        extra["If-Match"] = ifMatch
        let headers = try mergeHeaders(base: options?.headers ?? [:], extra: extra)
        let effective = try mergeHeaders(base: transport.defaultHeaders, extra: headers)
        let conditional = hasHeader(effective, lowerName: "if-match") || hasHeader(effective, lowerName: "if-none-match")
        return try await transport.sendJSON(
            method: "PUT", path: path(bucket, key: key), bodyData: body, idempotent: !conditional,
            options: RequestOptions(timeout: options?.timeout, maxAttempts: options?.maxAttempts, headers: headers), files: true
        )
    }

    public func getObject(
        _ bucket: String, key: String, range: String? = nil, ifNoneMatch: String? = nil, ifMatch: String? = nil,
        disposition: String? = nil, options: RequestOptions? = nil
    ) async throws -> DownloadedObject {
        var extra: [String: String] = [:]
        extra["Range"] = range.map { $0.hasPrefix("bytes=") ? $0 : "bytes=" + $0 }
        extra["If-None-Match"] = ifNoneMatch
        extra["If-Match"] = ifMatch
        let headers = try mergeHeaders(base: options?.headers ?? [:], extra: extra)
        return try await transport.sendJSON(
            method: "GET", path: path(bucket, key: key), query: disposition.map { [("disposition", $0)] } ?? [],
            options: RequestOptions(timeout: options?.timeout, maxAttempts: options?.maxAttempts, headers: headers),
            files: true, download: { DownloadedObject(key: key, body: $0, status: $1, headers: $2) }
        )
    }

    public func deleteObject(_ bucket: String, key: String, options: RequestOptions? = nil) async throws -> DeletedResponse {
        try await transport.sendJSON(
            method: "DELETE", path: path(bucket, key: key), idempotent: true, options: options, files: true
        )
    }
}
