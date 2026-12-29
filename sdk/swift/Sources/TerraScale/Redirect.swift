import Foundation
#if canImport(FoundationNetworking)
@preconcurrency import FoundationNetworking
#endif

private let readPostSuffixes = [
    "/query",
    "/search",
    "/vector-search",
    "/aggregate",
    "/live",
    "/database-directory/resolve",
    "/projects/invites/preview",
]

func isWrite(method: String, path: String) -> Bool {
    switch method {
    case "GET", "HEAD":
        return false
    case "POST":
        let route = routeOf(path)
        return !readPostSuffixes.contains { route.hasSuffix($0) }
    default:
        return true
    }
}

private func routeOf(_ path: String) -> String {
    String(path.prefix { $0 != "?" })
}

func redirectError(method: String, path: String, response: HTTPURLResponse, followed: Bool) -> TerraScaleError? {
    guard followed || [301, 302, 303, 307, 308].contains(response.statusCode), isWrite(method: method, path: path) else {
        return nil
    }
    var message = "This address redirects to another address. Use the final address as the base URL."
    let location = followed ? response.url?.absoluteString : extractHeaders(response)["location"]
    if let location,
       let target = URL(string: location, relativeTo: response.url)?.absoluteURL,
       let parts = URLComponents(url: target, resolvingAgainstBaseURL: true),
       let scheme = parts.scheme,
       let host = parts.percentEncodedHost, !host.isEmpty {
        let route = routeOf(path)
        let landing = parts.percentEncodedPath
        let port = parts.port.map { ":\($0)" } ?? ""
        let prefix = landing.hasSuffix(route) ? String(landing.dropLast(route.count)) : ""
        message = "This address redirects to \(scheme)://\(host)\(port)\(prefix). Use that as the base URL."
    }
    return TerraScaleError(
        kind: .http,
        code: "redirected",
        message: message,
        status: response.statusCode,
        outcomeUnknown: followed
    )
}

class RedirectGuard: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest,
        completionHandler: @escaping (URLRequest?) -> Void
    ) {
        guard let original = task.originalRequest,
              !isWrite(method: original.httpMethod ?? "GET", path: original.url?.path ?? "") else {
            completionHandler(nil)
            return
        }
        var next = request
        if next.url?.host?.lowercased() != original.url?.host?.lowercased() {
            next.setValue(nil, forHTTPHeaderField: "Authorization")
        }
        completionHandler(next)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {}
}

final class GuardedSession: Sendable {
    let session: URLSession

    init(like session: URLSession) {
        let config = session.configuration
        config.httpMaximumConnectionsPerHost = 64
        config.urlCache = nil
        config.requestCachePolicy = .reloadIgnoringLocalCacheData
        self.session = URLSession(configuration: config, delegate: RedirectGuard(), delegateQueue: nil)
    }

    deinit {
        session.finishTasksAndInvalidate()
    }
}
