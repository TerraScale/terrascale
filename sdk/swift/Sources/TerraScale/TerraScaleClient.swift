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
        session: URLSession = .shared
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
            session: session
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
        session: URLSession = .shared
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
            session: session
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

    public func db(_ database: String, projectId: String? = nil) -> DatabaseClient {
        DatabaseClient(transport: transport, projectId: projectId, name: database)
    }

    public var description: String {
        "TerraScaleClient(url: \(url))"
    }
}
