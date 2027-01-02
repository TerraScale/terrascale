import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

public struct TerraScaleClient: Sendable, CustomStringConvertible {
    private let transport: TerraScaleTransport

    public init(
        url: String,
        tokenProvider: TokenProvider? = nil,
        token: String? = nil,
        headers: [String: String] = [:],
        timeout: TimeInterval? = terraScaleDefaultTimeout,
        maxAttempts: Int = terraScaleDefaultMaxAttempts,
        bookmark: String? = nil,
        forwardBookmarks: Bool = true,
        session: URLSession = .shared,
        autoBatch: Bool = true
    ) throws {
        self.transport = try TerraScaleTransport(
            baseURL: url,
            token: token,
            tokenSource: tokenProvider.map { TokenSource(provider: $0) },
            headers: headers,
            timeout: timeout,
            maxAttempts: maxAttempts,
            bookmark: bookmark,
            forwardBookmarks: forwardBookmarks,
            session: session,
            autoBatch: autoBatch
        )
    }

    public init(
        url: URL,
        tokenProvider: TokenProvider? = nil,
        token: String? = nil,
        headers: [String: String] = [:],
        timeout: TimeInterval? = terraScaleDefaultTimeout,
        maxAttempts: Int = terraScaleDefaultMaxAttempts,
        bookmark: String? = nil,
        forwardBookmarks: Bool = true,
        session: URLSession = .shared,
        autoBatch: Bool = true
    ) throws {
        try self.init(
            url: url.absoluteString,
            tokenProvider: tokenProvider,
            token: token,
            headers: headers,
            timeout: timeout,
            maxAttempts: maxAttempts,
            bookmark: bookmark,
            forwardBookmarks: forwardBookmarks,
            session: session,
            autoBatch: autoBatch
        )
    }

    private init(transport: TerraScaleTransport) {
        self.transport = transport
    }

    public var url: String { transport.baseURL }

    public var token: String? { transport.token }

    public var bookmark: String? { transport.bookmark }

    public func setToken(_ token: String?) {
        transport.setToken(token)
    }

    public func setBookmark(_ bookmark: String?) {
        transport.setBookmark(bookmark)
    }

    public func withToken(_ token: String?) -> TerraScaleClient {
        TerraScaleClient(transport: transport.withToken(token))
    }

    public func withHeaders(_ headers: [String: String]) throws -> TerraScaleClient {
        TerraScaleClient(transport: try transport.withHeaders(headers))
    }

    public func callFunction(
        _ function: String,
        handler: String,
        args: JSONValue? = nil,
        projectId: String? = nil,
        environment: String? = nil,
        idempotencyKey: String? = nil,
        options: RequestOptions? = nil
    ) async throws -> JSONValue {
        try await callFunctionRequest(
            transport: transport,
            projectId: projectId,
            function: function,
            handler: handler,
            args: args,
            environment: environment,
            idempotencyKey: idempotencyKey,
            options: options
        )
    }

    public func files(projectId: String? = nil) -> FilesClient {
        FilesClient(transport: transport, projectId: projectId, tenantId: nil)
    }

    public func ensureTenant(
        type: String, externalId: String, displayName: String, attributes: [String: String]? = nil,
        projectId: String? = nil, options: RequestOptions? = nil
    ) async throws -> TenantInfo {
        try await files(projectId: projectId).ensureTenant(
            type: type, externalId: externalId, displayName: displayName, attributes: attributes, options: options
        )
    }

    public func db(_ database: String, projectId: String? = nil) -> DatabaseClient {
        DatabaseClient(transport: transport, projectId: projectId, name: database)
    }

    public func listProjectQueues(
        projectId: String? = nil,
        options: ProjectQueueListOptions? = nil
    ) async throws -> ProjectQueuesResponse {
        try await listProjectQueuesRequest(transport: transport, projectId: projectId, options: options)
    }

    public func getProjectQueueMetrics(
        projectId: String? = nil,
        range: String,
        database: String? = nil,
        options: RequestOptions? = nil
    ) async throws -> ProjectQueueMetricsResponse {
        try await getProjectQueueMetricsRequest(
            transport: transport,
            projectId: projectId,
            range: range,
            database: database,
            options: options
        )
    }

    public func close() async {
        await transport.close()
    }

    public var description: String {
        "TerraScaleClient(url: \(url))"
    }
}
