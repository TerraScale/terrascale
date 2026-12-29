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

func bookmarkScope(_ path: String) -> String {
    let route = path.split(separator: "?", maxSplits: 1, omittingEmptySubsequences: false).first.map(String.init) ?? path
    let parts = route.split(separator: "/", omittingEmptySubsequences: true)
    if parts.count >= 4, parts[0] == "projects", parts[2] == "databases" {
        return "\(parts[1])/\(parts[3])"
    }
    if parts.count >= 2, parts[0] == "databases" {
        return "/\(parts[1])"
    }
    return ""
}

private struct ParsedBookmark: Sendable {
    let originNode: String
    let seq: UInt64
    let hlc: UInt64
}

private struct BookmarkMark: Sendable {
    let raw: String
    let parsed: ParsedBookmark
}

private func parseBookmark(_ raw: String?) -> ParsedBookmark? {
    guard let raw else {
        return nil
    }
    let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
    guard !trimmed.isEmpty, isValidHeaderValue(trimmed) else {
        return nil
    }
    guard let lastColon = trimmed.lastIndex(of: ":") else {
        return nil
    }
    let hlcPart = trimmed[trimmed.index(after: lastColon)..<trimmed.endIndex]
    guard !hlcPart.isEmpty, hlcPart.utf8.allSatisfy({ $0 >= 0x30 && $0 <= 0x39 }), let hlc = UInt64(hlcPart) else {
        return nil
    }
    let beforeHlc = trimmed[trimmed.startIndex..<lastColon]
    guard let secondColon = beforeHlc.lastIndex(of: ":") else {
        return nil
    }
    let seqPart = beforeHlc[beforeHlc.index(after: secondColon)..<beforeHlc.endIndex]
    guard !seqPart.isEmpty, seqPart.utf8.allSatisfy({ $0 >= 0x30 && $0 <= 0x39 }), let seq = UInt64(seqPart) else {
        return nil
    }
    let origin = beforeHlc[beforeHlc.startIndex..<secondColon]
    guard !origin.isEmpty else {
        return nil
    }
    return ParsedBookmark(originNode: String(origin), seq: seq, hlc: hlc)
}

private func isNewerBookmark(_ candidate: ParsedBookmark, than current: ParsedBookmark?) -> Bool {
    guard let current else {
        return true
    }
    return candidate.hlc > current.hlc || (candidate.hlc == current.hlc && candidate.seq > current.seq)
}

private func toBookmarkMark(_ raw: String?) -> BookmarkMark? {
    guard let raw, let parsed = parseBookmark(raw) else {
        return nil
    }
    return BookmarkMark(raw: raw.trimmingCharacters(in: .whitespacesAndNewlines), parsed: parsed)
}

private func newerMark(_ left: BookmarkMark?, _ right: BookmarkMark?) -> BookmarkMark? {
    guard let left else {
        return right
    }
    guard let right, isNewerBookmark(right.parsed, than: left.parsed) else {
        return left
    }
    return right
}

final class SessionBox: @unchecked Sendable {
    private let lock = NSLock()
    private var tokenValue: String?
    private var marks: [String: BookmarkMark] = [:]
    private var pinned: BookmarkMark?
    private var latest: BookmarkMark?
    private var revisionValue: UInt64 = 1
    private var nextListenerID: UInt64 = 1
    private var listeners: [UInt64: @Sendable () -> Void] = [:]
    let readTokens = ReadTokenCache()

    init(token: String?, bookmark: String?) {
        self.tokenValue = token
        let mark = toBookmarkMark(bookmark)
        self.pinned = mark
        self.latest = mark
    }

    var token: String? {
        lock.lock()
        defer { lock.unlock() }
        return tokenValue
    }

    var bookmark: String? {
        lock.lock()
        defer { lock.unlock() }
        return latest?.raw
    }

    var revision: UInt64 {
        lock.lock()
        defer { lock.unlock() }
        return revisionValue
    }

    func bookmark(forScope scope: String) -> String? {
        lock.lock()
        defer { lock.unlock() }
        return newerMark(marks[scope], pinned)?.raw
    }

    func onSessionChange(_ listener: @escaping @Sendable () -> Void) -> @Sendable () -> Void {
        lock.lock()
        let id = nextListenerID
        nextListenerID &+= 1
        listeners[id] = listener
        lock.unlock()
        return { [weak self] in
            guard let self else {
                return
            }
            self.lock.lock()
            self.listeners.removeValue(forKey: id)
            self.lock.unlock()
        }
    }

    func setToken(_ value: String?) {
        readTokens.clear()
        let callbacks: [@Sendable () -> Void]
        lock.lock()
        if value != tokenValue {
            revisionValue &+= 1
            pinned = nil
            latest = nil
            marks.removeAll()
            tokenValue = value
            callbacks = Array(listeners.values)
        } else {
            tokenValue = value
            callbacks = []
        }
        lock.unlock()
        for callback in callbacks {
            callback()
        }
    }

    func setBookmark(_ value: String?) {
        let mark = toBookmarkMark(value)
        lock.lock()
        pinned = mark
        latest = mark
        if mark == nil {
            marks.removeAll()
        }
        lock.unlock()
    }

    func observeBookmark(_ value: String?, scope: String, expectedRevision: UInt64) {
        guard let trimmed = value?.trimmingCharacters(in: .whitespacesAndNewlines), !trimmed.isEmpty else {
            return
        }
        lock.lock()
        defer { lock.unlock() }
        guard revisionValue == expectedRevision else {
            return
        }
        let current = marks[scope]
        if let current, trimmed == current.raw {
            return
        }
        if let mark = toBookmarkMark(trimmed), isNewerBookmark(mark.parsed, than: current?.parsed) {
            marks[scope] = mark
            latest = newerMark(latest, mark)
        }
    }
}

final class TerraScaleTransport: Sendable {
    let baseURL: String
    let sessionBox: SessionBox
    let tokenSource: TokenSource?
    private let exclusiveToken: Bool
    let defaultHeaders: [String: String]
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
        await queueBatchers.close()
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
        as responseType: R.Type = R.self
    ) async throws -> R {
        let requestHeaders = try mergeHeaders(base: defaultHeaders, extra: options?.headers)
        let hasAuthOverride = hasHeader(requestHeaders, lowerName: "authorization")
        let hasAccept = hasHeader(requestHeaders, lowerName: "accept")
        let hasBookmarkHeader = hasHeader(requestHeaders, lowerName: terraScaleBookmarkHeader)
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
        let startRevision = expectedRevision ?? sessionBox.revision

        var edgeTokenFailed = false
        var refreshed = false
        var renewedToken: String?
        var attempt = 1

        while true {
            if Task.isCancelled || sessionBox.revision != startRevision {
                throw TerraScaleError(
                    kind: .aborted,
                    code: "aborted",
                    message: "Request was aborted."
                )
            }

            let currentBookmark = forwardBookmarks && !hasBookmarkHeader ? sessionBox.bookmark(forScope: scope) : nil
            let effectiveHasBookmark = hasBookmarkHeader || currentBookmark != nil
            let readProjectKey = (hasAuthOverride || effectiveHasBookmark)
                ? nil
                : eligibleReadProjectKey(method: method, path: path)
            let resolvedAuth = try await resolveToken(renewedToken: renewedToken)
            if let bearer = resolvedAuth.token, !isValidHeaderValue(bearer) {
                throw TerraScaleError(
                    kind: resolvedAuth.fromProvider ? .network : .invalid,
                    code: resolvedAuth.fromProvider ? "token_unavailable" : "invalid_request",
                    message: resolvedAuth.fromProvider
                        ? "The token provider returned a token that is not a valid HTTP header value."
                        : "The supplied token is not a valid HTTP header value; the request was not sent."
                )
            }

            var usedEdgeToken: String?
            var attemptPath = path
            if !edgeTokenFailed,
               let readProjectKey,
               let cached = sessionBox.readTokens.get(projectKey: readProjectKey, bearer: resolvedAuth.token) {
                usedEdgeToken = cached.token
                if inferredProject {
                    attemptPath = "/projects/\(try encodePathSegment(cached.projectId))\(path)"
                }
            }
            let url = try buildRequestURL(baseURL: baseURL, path: attemptPath, query: query)

            let remaining = try remainingTimeout(deadline: deadline, configuredTimeout: effectiveTimeout)
            var urlRequest = URLRequest(url: url)
            urlRequest.httpMethod = method
            if let remaining {
                urlRequest.timeoutInterval = remaining
            }
            for (name, value) in requestHeaders {
                urlRequest.setValue(value, forHTTPHeaderField: name)
            }
            if !hasAccept {
                urlRequest.setValue("application/json", forHTTPHeaderField: "Accept")
            }
            if let bodyData {
                urlRequest.httpBody = bodyData
                if !hasHeader(requestHeaders, lowerName: "content-type") {
                    urlRequest.setValue("application/json", forHTTPHeaderField: "Content-Type")
                }
            }
            if !hasAuthOverride, let bearer = usedEdgeToken ?? resolvedAuth.token {
                urlRequest.setValue("Bearer \(bearer)", forHTTPHeaderField: "Authorization")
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
                    throw TerraScaleError(
                        kind: .network,
                        code: "network_error",
                        message: "Received a non-HTTP response."
                    )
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
                        sessionBox.readTokens.observe(
                            responseHeaders[terraScaleReadTokenHeader],
                            bearer: resolvedAuth.token,
                            inferredProject: inferredProject
                        )
                    } else if httpResponse.statusCode == 401 || httpResponse.statusCode == 403 {
                        if httpResponse.statusCode == 401, let usedEdgeToken, let readProjectKey {
                            sessionBox.readTokens.evict(projectKey: readProjectKey, token: usedEdgeToken)
                        } else {
                            sessionBox.readTokens.clear()
                        }
                    }
                }
                if (200..<300).contains(httpResponse.statusCode) {
                    return try decodeResponseJSON(data, status: httpResponse.statusCode, as: responseType)
                }
                throw parseHTTPError(
                    status: httpResponse.statusCode,
                    headers: responseHeaders,
                    bodyData: data
                )
            } catch let error as TerraScaleError {
                if error.kind == .http,
                   error.status == 401,
                   let usedEdgeToken,
                   let readProjectKey {
                    sessionBox.readTokens.evict(projectKey: readProjectKey, token: usedEdgeToken)
                    edgeTokenFailed = true
                    continue
                }
                if error.kind == .http,
                   error.status == 401,
                   resolvedAuth.fromProvider,
                   !hasAuthOverride,
                   !refreshed {
                    refreshed = true
                    if let source = tokenSource {
                        let latest = await source.last
                        let next: String?
                        if let latest, latest != resolvedAuth.token {
                            next = latest
                        } else {
                            next = try? await source.refresh()
                        }
                        if let next, !next.isEmpty, next != resolvedAuth.token {
                            sessionBox.readTokens.clear()
                            renewedToken = next
                            continue
                        }
                    }
                }

                let verdict = judgeRetry(error: error, idempotent: isIdempotent)
                let annotated = error.withRetryInfo(
                    retryable: verdict.retry,
                    outcomeUnknown: verdict.outcomeUnknown
                )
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
                throw TerraScaleError(
                    kind: .timeout,
                    code: "timeout",
                    message: "Request timed out after \(ms)ms."
                )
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
        if data.isEmpty || data.allSatisfy({ $0 == 0x20 || $0 == 0x0A || $0 == 0x0D || $0 == 0x09 }) {
            throw TerraScaleError(
                kind: .parse,
                code: "empty_response",
                message: "Expected a JSON response body but the body was empty.",
                status: status
            )
        }
        do {
            return try sharedJSONCodec.decode(R.self, from: data)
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

func extractHeaders(_ response: HTTPURLResponse) -> [String: String] {
    var result: [String: String] = [:]
    for (rawKey, rawValue) in response.allHeaderFields {
        if let key = rawKey as? String, let value = rawValue as? String {
            result[key.lowercased()] = value
        }
    }
    return result
}

private func validateAndCopyHeaders(_ headers: [String: String]) throws -> [String: String] {
    var copy: [String: String] = [:]
    for (name, value) in headers {
        if !isValidHeaderName(name) || !isValidHeaderValue(value) {
            let subject = isValidHeaderName(name) ? "The \(name) header" : "A header"
            throw TerraScaleError(
                kind: .invalid,
                code: "invalid_request",
                message: "\(subject) has a name or value that is not valid in HTTP; the request was not sent."
            )
        }
        let lower = name.lowercased()
        for existing in copy.keys where existing.lowercased() == lower {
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
        let lower = name.lowercased()
        for existing in merged.keys where existing.lowercased() == lower {
            merged.removeValue(forKey: existing)
        }
        merged[name] = value
    }
    return merged
}

func hasHeader(_ headers: [String: String], lowerName: String) -> Bool {
    headers.keys.contains { $0.lowercased() == lowerName }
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
        if error.status == 429 {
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
