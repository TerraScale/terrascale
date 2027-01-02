import Foundation
#if canImport(FoundationNetworking)
@preconcurrency import FoundationNetworking
#endif

public let terraScaleDefaultTimeout: TimeInterval = 30
public let terraScaleDefaultMaxAttempts = 3
public let terraScaleMaxRetryAfterSeconds = 5
public let terraScaleBookmarkHeader = "x-terrascale-bookmark"

private let baseRetryDelayMs = 100
private let maxRetryDelayMs = 2000

final class TerraScaleTransport: Sendable {
    let baseURL: String
    let sessionBox: SessionBox
    let tokenSource: TokenSource?
    private let exclusiveToken: Bool
    let defaultHeaders: [String: String]
    let hasDefaultAccept: Bool
    let hasDefaultContentType: Bool
    let hasDefaultAuth: Bool
    let hasDefaultBookmark: Bool
    private let timeout: TimeInterval?
    private let maxAttempts: Int
    let forwardBookmarks: Bool
    let session: URLSession
    let autoBatch: Bool
    let queueBatchers: QueueAutoBatcherRegistry
    let headersKey: String
    private let guarded: GuardedSession?

    init(
        baseURL: String,
        token: String? = nil,
        tokenSource: TokenSource? = nil,
        exclusiveToken: Bool = false,
        headers: [String: String] = [:],
        timeout: TimeInterval? = terraScaleDefaultTimeout,
        maxAttempts: Int = terraScaleDefaultMaxAttempts,
        bookmark: String? = nil,
        forwardBookmarks: Bool = true,
        session: URLSession = .shared,
        autoBatch: Bool = true
    ) throws {
        self.baseURL = try validateAndNormalizeBaseURL(baseURL)
        self.sessionBox = SessionBox(token: token, bookmark: bookmark)
        self.tokenSource = tokenSource
        self.exclusiveToken = exclusiveToken
        let validated = try validateAndCopyHeaders(headers)
        self.defaultHeaders = validated
        self.headersKey = validated.isEmpty ? "" : validated.keys.sorted().map { "\($0)=\(validated[$0] ?? "")" }.joined(separator: "\n")
        self.hasDefaultAccept = hasHeader(validated, lowerName: "accept")
        self.hasDefaultContentType = hasHeader(validated, lowerName: "content-type")
        self.hasDefaultAuth = hasHeader(validated, lowerName: "authorization")
        self.hasDefaultBookmark = hasHeader(validated, lowerName: terraScaleBookmarkHeader)
        self.timeout = timeout
        self.maxAttempts = max(1, maxAttempts)
        self.forwardBookmarks = forwardBookmarks
        self.session = session
        self.autoBatch = autoBatch
        self.queueBatchers = QueueAutoBatcherRegistry()
        self.guarded = session.delegate == nil ? GuardedSession(like: session) : nil
    }

    private init(
        validatedBaseURL: String,
        sessionBox: SessionBox,
        tokenSource: TokenSource?,
        exclusiveToken: Bool,
        validatedHeaders: [String: String],
        timeout: TimeInterval?,
        maxAttempts: Int,
        forwardBookmarks: Bool,
        session: URLSession,
        guarded: GuardedSession?,
        autoBatch: Bool,
        queueBatchers: QueueAutoBatcherRegistry
    ) {
        self.baseURL = validatedBaseURL
        self.sessionBox = sessionBox
        self.tokenSource = tokenSource
        self.exclusiveToken = exclusiveToken
        self.defaultHeaders = validatedHeaders
        self.headersKey = validatedHeaders.isEmpty ? "" : validatedHeaders.keys.sorted().map { "\($0)=\(validatedHeaders[$0] ?? "")" }.joined(separator: "\n")
        self.hasDefaultAccept = hasHeader(validatedHeaders, lowerName: "accept")
        self.hasDefaultContentType = hasHeader(validatedHeaders, lowerName: "content-type")
        self.hasDefaultAuth = hasHeader(validatedHeaders, lowerName: "authorization")
        self.hasDefaultBookmark = hasHeader(validatedHeaders, lowerName: terraScaleBookmarkHeader)
        self.timeout = timeout
        self.maxAttempts = maxAttempts
        self.forwardBookmarks = forwardBookmarks
        self.session = session
        self.guarded = guarded
        self.autoBatch = autoBatch
        self.queueBatchers = queueBatchers
    }

    var token: String? { sessionBox.token }
    var bookmark: String? { sessionBox.bookmark }

    func setToken(_ value: String?) {
        sessionBox.setToken(value)
    }

    func setBookmark(_ value: String?) {
        sessionBox.setBookmark(value)
    }

    func withToken(_ value: String?) -> TerraScaleTransport {
        TerraScaleTransport(
            validatedBaseURL: baseURL,
            sessionBox: SessionBox(token: value, bookmark: nil),
            tokenSource: nil,
            exclusiveToken: true,
            validatedHeaders: defaultHeaders,
            timeout: timeout,
            maxAttempts: maxAttempts,
            forwardBookmarks: forwardBookmarks,
            session: session,
            guarded: guarded,
            autoBatch: autoBatch,
            queueBatchers: queueBatchers
        )
    }

    func withHeaders(_ headers: [String: String]) throws -> TerraScaleTransport {
        let merged = try mergeHeaders(base: defaultHeaders, extra: headers)
        return TerraScaleTransport(
            validatedBaseURL: baseURL,
            sessionBox: sessionBox,
            tokenSource: tokenSource,
            exclusiveToken: exclusiveToken,
            validatedHeaders: merged,
            timeout: timeout,
            maxAttempts: maxAttempts,
            forwardBookmarks: forwardBookmarks,
            session: session,
            guarded: guarded,
            autoBatch: autoBatch,
            queueBatchers: queueBatchers
        )
    }

    func close() async {
        queueBatchers.close()
    }

    func resolveBatchCredential() async throws -> BatchCredential {
        let startRevision = sessionBox.revision
        let resolved = try await resolveToken(renewedToken: nil)
        return BatchCredential(
            revision: startRevision,
            token: resolved.token,
            fromProvider: resolved.fromProvider
        )
    }

    func sendJSON<R: Decodable & Sendable>(
        method: String,
        path: String,
        query: [(String, String)] = [],
        bodyData: Data? = nil,
        idempotent: Bool? = nil,
        options: RequestOptions? = nil,
        expectedRevision: UInt64? = nil,
        files: Bool = false,
        download: (@Sendable (Data, Int, [String: String]) -> R)? = nil,
        rawResponse: (@Sendable (Data) -> R)? = nil,
        as responseType: R.Type = R.self
    ) async throws -> R {
        let extraHeaders = options?.headers
        let hasExtraHeaders = extraHeaders?.isEmpty == false
        let requestHeaders = hasExtraHeaders ? try mergeHeaders(base: defaultHeaders, extra: extraHeaders) : defaultHeaders
        let hasAuthOverride = hasExtraHeaders ? hasHeader(requestHeaders, lowerName: "authorization") : hasDefaultAuth
        let hasAccept = hasExtraHeaders ? hasHeader(requestHeaders, lowerName: "accept") : hasDefaultAccept
        let hasContentType = hasExtraHeaders ? hasHeader(requestHeaders, lowerName: "content-type") : hasDefaultContentType
        let hasBookmarkHeader = hasExtraHeaders ? hasHeader(requestHeaders, lowerName: terraScaleBookmarkHeader) : hasDefaultBookmark
        let scope = bookmarkScope(path)
        let inferredProject = isInferredProjectPath(path)
        let isIdempotent = idempotent ?? (method == "GET" || method == "HEAD")
        let resolvedMaxAttempts = max(1, options?.maxAttempts ?? maxAttempts)
        let effectiveTimeout = options?.timeout ?? timeout
        let deadline: Date? = {
            guard let effectiveTimeout, effectiveTimeout > 0, effectiveTimeout.isFinite else {
                return nil
            }
            return Date().addingTimeInterval(effectiveTimeout)
        }()
        let wantBookmark = forwardBookmarks && !hasBookmarkHeader
        let initialSnap = sessionBox.snapshot(forScope: scope, wantBookmark: wantBookmark)
        let startRevision = expectedRevision ?? initialSnap.revision

        var firstRequest = true
        var edgeTokenFailed = false
        var refreshed = false
        var renewedToken: String?
        var attempt = 1

        while true {
            let snap = firstRequest ? initialSnap : sessionBox.snapshot(forScope: scope, wantBookmark: wantBookmark)
            firstRequest = false
            if Task.isCancelled || snap.revision != startRevision {
                throw TerraScaleError(kind: .aborted, code: "aborted", message: "Request was aborted.")
            }

            let currentBookmark = snap.bookmark
            let readProjectKey = (hasAuthOverride || hasBookmarkHeader || currentBookmark != nil)
                ? nil
                : eligibleReadProjectKey(method: method, path: path)

            let resolvedToken: String?
            let resolvedBearerHeader: String?
            let resolvedFromProvider: Bool
            if renewedToken == nil, let staticToken = snap.token, !staticToken.isEmpty {
                if !snap.tokenValid {
                    throw invalidTokenError(fromProvider: false)
                }
                resolvedToken = staticToken
                resolvedBearerHeader = snap.bearerHeader
                resolvedFromProvider = false
            } else {
                let auth = try await resolveToken(renewedToken: renewedToken)
                if let bearer = auth.token, !isValidHeaderValue(bearer) {
                    throw invalidTokenError(fromProvider: auth.fromProvider)
                }
                resolvedToken = auth.token
                resolvedBearerHeader = auth.token.map { "Bearer \($0)" }
                resolvedFromProvider = auth.fromProvider
            }

            var usedEdgeToken: String?
            var attemptPath = path
            if !edgeTokenFailed,
               let readProjectKey,
               let cached = sessionBox.readTokens.get(projectKey: readProjectKey, bearer: resolvedToken) {
                usedEdgeToken = cached.token
                if inferredProject {
                    attemptPath = "/projects/\(try encodePathSegment(cached.projectId))\(path)"
                }
            }
            let url = try buildRequestURL(baseURL: files ? filesBaseURL(baseURL) : baseURL, path: attemptPath, query: query)
            let remaining = try remainingTimeout(deadline: deadline, configuredTimeout: effectiveTimeout)
            var urlRequest = URLRequest(url: url)
            urlRequest.httpMethod = method
            if let remaining {
                urlRequest.timeoutInterval = remaining
            }
            if !requestHeaders.isEmpty {
                for (name, value) in requestHeaders {
                    urlRequest.setValue(value, forHTTPHeaderField: name)
                }
            }
            if !hasAccept && download != nil {
                urlRequest.setValue("*/*", forHTTPHeaderField: "Accept")
            } else if !hasAccept {
                urlRequest.setValue(rawResponse == nil ? "application/json" : "application/x-ndjson", forHTTPHeaderField: "Accept")
            }
            if let bodyData {
                urlRequest.httpBody = bodyData
                if !hasContentType {
                    urlRequest.setValue("application/json", forHTTPHeaderField: "Content-Type")
                }
            }
            if !hasAuthOverride {
                if let usedEdgeToken {
                    urlRequest.setValue("Bearer \(usedEdgeToken)", forHTTPHeaderField: "Authorization")
                } else if let resolvedBearerHeader {
                    urlRequest.setValue(resolvedBearerHeader, forHTTPHeaderField: "Authorization")
                }
            }
            if let currentBookmark {
                urlRequest.setValue(currentBookmark, forHTTPHeaderField: "X-TerraScale-Bookmark")
            }

            do {
                let (data, response) = try await performRequest(
                    urlRequest,
                    configuredTimeout: effectiveTimeout,
                    remaining: remaining
                )
                guard let httpResponse = response as? HTTPURLResponse else {
                    throw TerraScaleError(kind: .network, code: "network_error", message: "Received a non-HTTP response.")
                }
                #if canImport(FoundationNetworking)
                let followed = session.delegate != nil && httpResponse.url != urlRequest.url
                #else
                let followed = false
                #endif
                if let error = redirectError(method: method, path: path, response: httpResponse, followed: followed) {
                    throw error
                }
                let responseHeaders = extractHeaders(httpResponse)
                if let observed = responseHeaders[terraScaleBookmarkHeader] {
                    sessionBox.observeBookmark(observed, scope: scope, expectedRevision: startRevision)
                }
                if sessionBox.revision == startRevision, !hasAuthOverride {
                    if (200..<300).contains(httpResponse.statusCode) || httpResponse.statusCode == 304 {
                        if let headerValue = responseHeaders[terraScaleReadTokenHeader] {
                            sessionBox.readTokens.observe(headerValue, bearer: resolvedToken, inferredProject: inferredProject)
                        }
                    } else if httpResponse.statusCode == 401 || httpResponse.statusCode == 403 {
                        if httpResponse.statusCode == 401, let usedEdgeToken, let readProjectKey {
                            sessionBox.readTokens.evict(projectKey: readProjectKey, token: usedEdgeToken)
                        } else {
                            sessionBox.readTokens.clear()
                        }
                    }
                }
                if let download, (200..<300).contains(httpResponse.statusCode) || httpResponse.statusCode == 304 {
                    return download(data, httpResponse.statusCode, responseHeaders)
                }
                if (200..<300).contains(httpResponse.statusCode) {
                    if let rawResponse { return rawResponse(data) }
                    return try decodeResponseJSON(data, status: httpResponse.statusCode, as: responseType)
                }
                throw parseHTTPError(status: httpResponse.statusCode, headers: responseHeaders, bodyData: data)
            } catch let error as TerraScaleError {
                if error.kind == .http, error.status == 401, let usedEdgeToken, let readProjectKey {
                    sessionBox.readTokens.evict(projectKey: readProjectKey, token: usedEdgeToken)
                    edgeTokenFailed = true
                    continue
                }
                if error.kind == .http, error.status == 401, resolvedFromProvider, !hasAuthOverride, !refreshed {
                    refreshed = true
                    if let source = tokenSource {
                        let latest = await source.last
                        let next = (latest != nil && latest != resolvedToken) ? latest : (try? await source.refresh())
                        if let next, !next.isEmpty, next != resolvedToken {
                            sessionBox.readTokens.clear()
                            renewedToken = next
                            continue
                        }
                    }
                }
                let verdict = judgeRetry(error: error, idempotent: isIdempotent)
                let annotated = error.withRetryInfo(retryable: verdict.retry, outcomeUnknown: verdict.outcomeUnknown)
                if !verdict.retry || attempt >= resolvedMaxAttempts {
                    throw annotated
                }
                guard let delayMs = retryDelayMs(error: error, attempt: attempt) else {
                    throw annotated
                }
                if let deadline, Date().addingTimeInterval(Double(delayMs) / 1000.0) >= deadline {
                    throw annotated
                }
                if delayMs > 0 {
                    do {
                        try await Task.sleep(nanoseconds: UInt64(delayMs) * 1_000_000)
                    } catch {
                        throw TerraScaleError(kind: .aborted, code: "aborted", message: "Request was aborted.")
                    }
                }
                attempt += 1
            }
        }
    }

    func resolveToken(renewedToken: String?) async throws -> (token: String?, fromProvider: Bool) {
        if let renewedToken {
            return (renewedToken, true)
        }
        let staticToken = sessionBox.token
        if exclusiveToken {
            guard let staticToken, !staticToken.isEmpty else {
                throw TerraScaleError(
                    kind: .invalid,
                    code: "empty_token",
                    message: "The supplied token is empty; the request was not sent."
                )
            }
            return (staticToken, false)
        }
        if let staticToken, !staticToken.isEmpty {
            return (staticToken, false)
        }
        if let tokenSource {
            let provided = try await tokenSource.get()
            return (provided, true)
        }
        return (nil, false)
    }

    private func remainingTimeout(deadline: Date?, configuredTimeout: TimeInterval?) throws -> TimeInterval? {
        guard let deadline else {
            return nil
        }
        let remaining = deadline.timeIntervalSinceNow
        if remaining <= 0 {
            let ms = Int((configuredTimeout ?? 0) * 1000)
            throw TerraScaleError(
                kind: .timeout,
                code: "timeout",
                message: "Request timed out after \(ms)ms.",
                retryable: true
            )
        }
        return remaining
    }

    private func performRequest(
        _ request: URLRequest,
        configuredTimeout: TimeInterval?,
        remaining: TimeInterval?
    ) async throws -> (Data, URLResponse) {
        do {
            #if canImport(FoundationNetworking)
            return try await performLinuxDataTask(request)
            #else
            let write = isWrite(method: request.httpMethod ?? "GET", path: request.url?.path ?? "")
            let sender = session.delegate == nil ? guarded?.session ?? session : session
            return try await sender.data(for: request, delegate: write ? RedirectGuard() : nil)
            #endif
        } catch is CancellationError {
            throw TerraScaleError(kind: .aborted, code: "aborted", message: "Request was aborted.")
        } catch let urlError as URLError {
            switch urlError.code {
            case .cancelled:
                throw TerraScaleError(kind: .aborted, code: "aborted", message: "Request was aborted.")
            case .timedOut:
                let ms = Int((configuredTimeout ?? remaining ?? 0) * 1000)
                throw TerraScaleError(kind: .timeout, code: "timeout", message: "Request timed out after \(ms)ms.")
            default:
                throw TerraScaleError(
                    kind: .network,
                    code: "network_error",
                    message: "Network request failed: \(urlError.localizedDescription)"
                )
            }
        } catch let error as TerraScaleError {
            throw error
        } catch {
            throw TerraScaleError(
                kind: .network,
                code: "network_error",
                message: "Network request failed: \(error.localizedDescription)"
            )
        }
    }

    #if canImport(FoundationNetworking)
    private final class LinuxTaskBox: @unchecked Sendable {
        private let lock = NSLock()
        private var task: URLSessionDataTask?
        private var cancelled = false

        func set(_ task: URLSessionDataTask) {
            lock.lock()
            let shouldCancel = cancelled
            self.task = task
            lock.unlock()
            if shouldCancel {
                task.cancel()
            }
        }

        func cancel() {
            lock.lock()
            cancelled = true
            let current = task
            lock.unlock()
            current?.cancel()
        }
    }

    private func performLinuxDataTask(_ request: URLRequest) async throws -> (Data, URLResponse) {
        let box = LinuxTaskBox()
        let sender = session.delegate == nil ? guarded?.session ?? session : session
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                let task = sender.dataTask(with: request) { data, response, error in
                    if let error {
                        continuation.resume(throwing: error)
                    } else if let data, let response {
                        continuation.resume(returning: (data, response))
                    } else {
                        continuation.resume(
                            throwing: TerraScaleError(
                                kind: .network,
                                code: "network_error",
                                message: "Network request returned no response."
                            )
                        )
                    }
                }
                box.set(task)
                task.resume()
            }
        } onCancel: {
            box.cancel()
        }
    }
    #endif

    private func decodeResponseJSON<R: Decodable>(_ data: Data, status: Int, as type: R.Type) throws -> R {
        if isBlankJSONBody(data) {
            throw TerraScaleError(
                kind: .parse,
                code: "empty_response",
                message: "Expected a JSON response body but the body was empty.",
                status: status
            )
        }
        do {
            return try decodeJSON(R.self, from: data)
        } catch {
            throw TerraScaleError(
                kind: .parse,
                code: "invalid_json",
                message: "Failed to parse JSON response: \(error.localizedDescription)",
                status: status
            )
        }
    }
}

private func invalidTokenError(fromProvider: Bool) -> TerraScaleError {
    TerraScaleError(
        kind: fromProvider ? .network : .invalid,
        code: fromProvider ? "token_unavailable" : "invalid_request",
        message: fromProvider
            ? "The token provider returned a token that is not a valid HTTP header value."
            : "The supplied token is not a valid HTTP header value; the request was not sent."
    )
}

private func isBlankJSONBody(_ data: Data) -> Bool {
    guard !data.isEmpty else {
        return true
    }
    for byte in data {
        if byte >= 0x80 {
            return String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == true
        }
        if !isASCIIWhitespace(byte) {
            return false
        }
    }
    return true
}

func extractHeaders(_ response: HTTPURLResponse) -> [String: String] {
    let fields = response.allHeaderFields
    var result = Dictionary<String, String>(minimumCapacity: fields.count)
    for (rawKey, rawValue) in fields {
        if let key = rawKey as? String, let value = rawValue as? String {
            result[lowercasedASCII(key)] = value
        }
    }
    return result
}

private func validateAndCopyHeaders(_ headers: [String: String]) throws -> [String: String] {
    var copy = Dictionary<String, String>(minimumCapacity: headers.count)
    for (name, value) in headers {
        let validName = isValidHeaderName(name)
        if !validName || !isValidHeaderValue(value) {
            let subject = validName ? "The \(name) header" : "A header"
            throw TerraScaleError(
                kind: .invalid,
                code: "invalid_request",
                message: "\(subject) has a name or value that is not valid in HTTP; the request was not sent."
            )
        }
        for existing in copy.keys where equalsIgnoreCaseASCII(existing, name) {
            copy.removeValue(forKey: existing)
        }
        copy[name] = value
    }
    return copy
}

func mergeHeaders(base: [String: String], extra: [String: String]?) throws -> [String: String] {
    guard let extra, !extra.isEmpty else {
        return base
    }
    var merged = base
    let validated = try validateAndCopyHeaders(extra)
    for (name, value) in validated {
        for existing in merged.keys where equalsIgnoreCaseASCII(existing, name) {
            merged.removeValue(forKey: existing)
        }
        merged[name] = value
    }
    return merged
}

func hasHeader(_ headers: [String: String], lowerName: String) -> Bool {
    headers.keys.contains { equalsIgnoreCaseASCII($0, lowerName) }
}

private func judgeRetry(error: TerraScaleError, idempotent: Bool) -> (retry: Bool, outcomeUnknown: Bool) {
    switch error.kind {
    case .http:
        if error.code == "redirected" {
            return (false, error.outcomeUnknown)
        }
        if terraScaleNonRetryableCodes.contains(error.code) {
            return (false, false)
        }
        if error.status == 429 || error.code == "queue_moving" || error.code == "strong_owner_unavailable" {
            return (true, false)
        }
        if error.status == 502 || error.status == 503 || error.status == 504 {
            return idempotent ? (true, false) : (false, true)
        }
        return (false, false)
    case .network, .timeout:
        return idempotent ? (true, false) : (false, true)
    case .aborted, .parse, .invalid:
        return (false, false)
    }
}

private func retryDelayMs(error: TerraScaleError, attempt: Int) -> Int? {
    if let hinted = error.retryAfterSeconds {
        return hinted > terraScaleMaxRetryAfterSeconds ? nil : hinted * 1000
    }
    let shift = min(max(0, attempt - 1), 16)
    let ceiling = min(maxRetryDelayMs, baseRetryDelayMs * (1 << shift))
    return Int(Double.random(in: 0..<Double(ceiling)))
}
