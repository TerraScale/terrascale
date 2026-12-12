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

final class SessionBox: @unchecked Sendable {
    private let lock = NSLock()
    private var tokenValue: String?
    private var bookmarkValue: String?
    private var revisionValue: UInt64 = 1

    init(token: String?, bookmark: String?) {
        self.tokenValue = token
        let trimmed = bookmark?.trimmingCharacters(in: .whitespacesAndNewlines)
        self.bookmarkValue = trimmed?.isEmpty == true ? nil : trimmed
    }

    var token: String? {
        lock.lock()
        defer { lock.unlock() }
        return tokenValue
    }

    var bookmark: String? {
        lock.lock()
        defer { lock.unlock() }
        return bookmarkValue
    }

    var revision: UInt64 {
        lock.lock()
        defer { lock.unlock() }
        return revisionValue
    }

    func setToken(_ value: String?) {
        lock.lock()
        if value != tokenValue {
            revisionValue &+= 1
        }
        tokenValue = value
        lock.unlock()
    }

    func setBookmark(_ value: String?) {
        let trimmed = value?.trimmingCharacters(in: .whitespacesAndNewlines)
        let normalized = trimmed?.isEmpty == true ? nil : trimmed
        lock.lock()
        bookmarkValue = normalized
        lock.unlock()
    }

    func observeBookmark(_ value: String?) {
        guard let trimmed = value?.trimmingCharacters(in: .whitespacesAndNewlines), !trimmed.isEmpty else {
            return
        }
        lock.lock()
        bookmarkValue = trimmed
        lock.unlock()
    }
}

final class TerraScaleTransport: Sendable {
    let baseURL: String
    private let sessionBox: SessionBox
    private let tokenSource: TokenSource?
    private let exclusiveToken: Bool
    private let defaultHeaders: [String: String]
    private let timeout: TimeInterval?
    private let maxAttempts: Int
    private let forwardBookmarks: Bool
    private let session: URLSession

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
        session: URLSession = .shared
    ) throws {
        self.baseURL = try validateAndNormalizeBaseURL(baseURL)
        self.sessionBox = SessionBox(token: token, bookmark: bookmark)
        self.tokenSource = tokenSource
        self.exclusiveToken = exclusiveToken
        self.defaultHeaders = try validateAndCopyHeaders(headers)
        self.timeout = timeout
        self.maxAttempts = max(1, maxAttempts)
        self.forwardBookmarks = forwardBookmarks
        self.session = session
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
        session: URLSession
    ) {
        self.baseURL = validatedBaseURL
        self.sessionBox = sessionBox
        self.tokenSource = tokenSource
        self.exclusiveToken = exclusiveToken
        self.defaultHeaders = validatedHeaders
        self.timeout = timeout
        self.maxAttempts = maxAttempts
        self.forwardBookmarks = forwardBookmarks
        self.session = session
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
            sessionBox: SessionBox(token: value, bookmark: sessionBox.bookmark),
            tokenSource: nil,
            exclusiveToken: true,
            validatedHeaders: defaultHeaders,
            timeout: timeout,
            maxAttempts: maxAttempts,
            forwardBookmarks: forwardBookmarks,
            session: session
        )
    }

    func withHeaders(_ headers: [String: String]) throws -> TerraScaleTransport {
        let merged = try mergeHeaders(base: defaultHeaders, extra: headers)
        return TerraScaleTransport(
            validatedBaseURL: baseURL,
            sessionBox: SessionBox(token: sessionBox.token, bookmark: sessionBox.bookmark),
            tokenSource: tokenSource,
            exclusiveToken: exclusiveToken,
            validatedHeaders: merged,
            timeout: timeout,
            maxAttempts: maxAttempts,
            forwardBookmarks: forwardBookmarks,
            session: session
        )
    }

    func sendJSON<R: Decodable & Sendable>(
        method: String,
        path: String,
        query: [(String, String)] = [],
        bodyData: Data? = nil,
        idempotent: Bool? = nil,
        options: RequestOptions? = nil,
        as responseType: R.Type = R.self
    ) async throws -> R {
        let requestHeaders = try mergeHeaders(base: defaultHeaders, extra: options?.headers)
        let hasAuthOverride = hasHeader(requestHeaders, lowerName: "authorization")
        let hasAccept = hasHeader(requestHeaders, lowerName: "accept")
        let hasBookmarkHeader = hasHeader(requestHeaders, lowerName: terraScaleBookmarkHeader)
        let url = try buildRequestURL(baseURL: baseURL, path: path, query: query)
        let isIdempotent = idempotent ?? (method == "GET" || method == "HEAD")
        let resolvedMaxAttempts = max(1, options?.maxAttempts ?? maxAttempts)
        let effectiveTimeout = options?.timeout ?? timeout
        let deadline: Date? = {
            guard let effectiveTimeout, effectiveTimeout > 0, effectiveTimeout.isFinite else {
                return nil
            }
            return Date().addingTimeInterval(effectiveTimeout)
        }()
        let startRevision = sessionBox.revision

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
            if !hasAuthOverride, let bearer = resolvedAuth.token {
                urlRequest.setValue("Bearer \(bearer)", forHTTPHeaderField: "Authorization")
            }
            if forwardBookmarks, !hasBookmarkHeader, let currentBookmark = sessionBox.bookmark {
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
                let responseHeaders = extractHeaders(httpResponse)
                if let observed = responseHeaders[terraScaleBookmarkHeader] {
                    sessionBox.observeBookmark(observed)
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

    private func resolveToken(renewedToken: String?) async throws -> (token: String?, fromProvider: Bool) {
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
            return try await session.data(for: request)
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
    private func performLinuxDataTask(_ request: URLRequest) async throws -> (Data, URLResponse) {
        try await withCheckedThrowingContinuation { continuation in
            let task = session.dataTask(with: request) { data, response, error in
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
            task.resume()
        }
    }
    #endif

    private func decodeResponseJSON<R: Decodable>(_ data: Data, status: Int, as type: R.Type) throws -> R {
        if data.isEmpty || (String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == true) {
            throw TerraScaleError(
                kind: .parse,
                code: "empty_response",
                message: "Expected a JSON response body but the body was empty.",
                status: status
            )
        }
        do {
            return try JSONDecoder().decode(R.self, from: data)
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

private func extractHeaders(_ response: HTTPURLResponse) -> [String: String] {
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

private func mergeHeaders(base: [String: String], extra: [String: String]?) throws -> [String: String] {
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

private func hasHeader(_ headers: [String: String], lowerName: String) -> Bool {
    headers.keys.contains { $0.lowercased() == lowerName }
}

private func judgeRetry(error: TerraScaleError, idempotent: Bool) -> (retry: Bool, outcomeUnknown: Bool) {
    switch error.kind {
    case .http:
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
