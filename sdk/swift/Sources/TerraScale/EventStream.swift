import Foundation
#if canImport(FoundationNetworking)
@preconcurrency import FoundationNetworking
#endif

private let maxEventStreamErrorBodyBytes = 65_536
private let eventStreamResourceTimeout: TimeInterval = 604_800

enum EventStreamPart: Sendable {
    case response(status: Int, headers: [String: String])
    case data(Data)
}

struct SSEEvent: Sendable, Equatable {
    let name: String
    let data: String
}

struct SSEParser {
    private let maxEventBytes: Int
    private var line: [UInt8] = []
    private var lastWasCR = false
    private var eventName = ""
    private var dataLines: [String] = []
    private var dataBytes = 0
    private(set) var retryMs: Int?

    init(maxEventBytes: Int) {
        self.maxEventBytes = max(1, maxEventBytes)
    }

    mutating func feed(_ chunk: Data) throws -> [SSEEvent] {
        var events: [SSEEvent] = []
        for byte in chunk {
            if byte == 0x0A {
                if lastWasCR {
                    lastWasCR = false
                    continue
                }
                if let event = processLine() {
                    events.append(event)
                }
            } else if byte == 0x0D {
                lastWasCR = true
                if let event = processLine() {
                    events.append(event)
                }
            } else {
                lastWasCR = false
                line.append(byte)
                if line.count + dataBytes > maxEventBytes {
                    throw eventTooLargeError()
                }
            }
        }
        return events
    }

    private func eventTooLargeError() -> TerraScaleError {
        TerraScaleError(
            kind: .parse,
            code: "event_too_large",
            message: "A live stream event exceeded \(maxEventBytes) bytes."
        )
    }

    private mutating func processLine() -> SSEEvent? {
        let current = line
        line.removeAll(keepingCapacity: true)
        if current.isEmpty {
            defer {
                eventName = ""
                dataLines.removeAll()
                dataBytes = 0
            }
            guard !dataLines.isEmpty else {
                return nil
            }
            return SSEEvent(
                name: eventName.isEmpty ? "message" : eventName,
                data: dataLines.joined(separator: "\n")
            )
        }
        if current.first == 0x3A {
            return nil
        }
        let field: String
        let value: String
        if let colon = current.firstIndex(of: 0x3A) {
            field = String(decoding: current[current.startIndex..<colon], as: UTF8.self)
            var valueStart = current.index(after: colon)
            if valueStart < current.endIndex, current[valueStart] == 0x20 {
                valueStart = current.index(after: valueStart)
            }
            value = String(decoding: current[valueStart..<current.endIndex], as: UTF8.self)
        } else {
            field = String(decoding: current, as: UTF8.self)
            value = ""
        }
        switch field {
        case "event":
            eventName = value
        case "data":
            dataLines.append(value)
            dataBytes += value.utf8.count + 1
        case "retry":
            if !value.isEmpty, value.utf8.allSatisfy({ $0 >= 0x30 && $0 <= 0x39 }), let parsed = Int(value) {
                retryMs = parsed
            }
        default:
            break
        }
        return nil
    }
}

final class EventStreamDelegate: RedirectGuard, URLSessionDataDelegate, @unchecked Sendable {
    private let lock = NSLock()
    private let continuation: AsyncThrowingStream<EventStreamPart, Error>.Continuation
    private var responded = false

    init(continuation: AsyncThrowingStream<EventStreamPart, Error>.Continuation) {
        self.continuation = continuation
    }

    private func emitResponseIfNeeded(_ response: URLResponse?) -> Bool {
        lock.lock()
        let alreadyResponded = responded
        responded = true
        lock.unlock()
        if alreadyResponded {
            return true
        }
        guard let http = response as? HTTPURLResponse else {
            return false
        }
        continuation.yield(.response(status: http.statusCode, headers: extractHeaders(http)))
        return true
    }

    func urlSession(
        _ session: URLSession,
        dataTask: URLSessionDataTask,
        didReceive response: URLResponse,
        completionHandler: @escaping (URLSession.ResponseDisposition) -> Void
    ) {
        guard emitResponseIfNeeded(response) else {
            continuation.finish(
                throwing: TerraScaleError(kind: .network, code: "network_error", message: "Received a non-HTTP response.")
            )
            completionHandler(.cancel)
            return
        }
        completionHandler(.allow)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        guard emitResponseIfNeeded(dataTask.response) else {
            continuation.finish(
                throwing: TerraScaleError(kind: .network, code: "network_error", message: "Received a non-HTTP response.")
            )
            dataTask.cancel()
            return
        }
        continuation.yield(.data(data))
    }

    override func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        if let error {
            continuation.finish(throwing: error)
        } else if emitResponseIfNeeded(task.response) {
            continuation.finish()
        } else {
            continuation.finish(
                throwing: TerraScaleError(kind: .network, code: "network_error", message: "Received a non-HTTP response.")
            )
        }
        session.finishTasksAndInvalidate()
    }
}

final class EventStreamConnection {
    private var iterator: AsyncThrowingStream<EventStreamPart, Error>.AsyncIterator
    private let cancelHandler: @Sendable () -> Void

    init(iterator: AsyncThrowingStream<EventStreamPart, Error>.AsyncIterator, cancel: @escaping @Sendable () -> Void) {
        self.iterator = iterator
        self.cancelHandler = cancel
    }

    func nextChunk() async throws -> Data? {
        while true {
            let part: EventStreamPart?
            do {
                part = try await iterator.next()
            } catch {
                throw mapEventStreamError(error)
            }
            guard let part else {
                return nil
            }
            if case .data(let data) = part {
                return data
            }
        }
    }

    func cancel() {
        cancelHandler()
    }

    deinit {
        cancelHandler()
    }
}

func mapEventStreamError(_ error: Error) -> TerraScaleError {
    if let error = error as? TerraScaleError {
        return error
    }
    if error is CancellationError {
        return TerraScaleError(kind: .aborted, code: "aborted", message: "Request was aborted.")
    }
    if let urlError = error as? URLError {
        switch urlError.code {
        case .cancelled:
            return TerraScaleError(kind: .aborted, code: "aborted", message: "Request was aborted.")
        case .timedOut:
            return TerraScaleError(
                kind: .timeout,
                code: "idle_timeout",
                message: "No data or heartbeat was received on the live stream in time."
            )
        default:
            return TerraScaleError(
                kind: .network,
                code: "network_error",
                message: "Network request failed: \(urlError.localizedDescription)"
            )
        }
    }
    return TerraScaleError(
        kind: .network,
        code: "network_error",
        message: "Network request failed: \(error.localizedDescription)"
    )
}

extension TerraScaleTransport {
    func connectEventStream(
        path: String,
        bodyData: Data,
        headers extra: [String: String]?,
        idleTimeout: TimeInterval,
        expectedRevision: UInt64? = nil
    ) async throws -> EventStreamConnection {
        let requestHeaders = try mergeHeaders(base: defaultHeaders, extra: extra)
        let hasAuthOverride = hasHeader(requestHeaders, lowerName: "authorization")
        let hasContentType = hasHeader(requestHeaders, lowerName: "content-type")
        let hasBookmarkHeader = hasHeader(requestHeaders, lowerName: terraScaleBookmarkHeader)
        let url = try buildRequestURL(baseURL: baseURL, path: path, query: [])
        let scope = bookmarkScope(path)
        let interval = idleTimeout > 0 && idleTimeout.isFinite ? idleTimeout : eventStreamResourceTimeout
        let startRevision = expectedRevision ?? sessionBox.revision
        var refreshed = false
        var renewedToken: String?

        while true {
            if Task.isCancelled || sessionBox.revision != startRevision {
                throw TerraScaleError(kind: .aborted, code: "aborted", message: "Request was aborted.")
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
            var urlRequest = URLRequest(url: url)
            urlRequest.httpMethod = "POST"
            urlRequest.timeoutInterval = interval
            urlRequest.httpBody = bodyData
            for (name, value) in requestHeaders where name.lowercased() != "accept" {
                urlRequest.setValue(value, forHTTPHeaderField: name)
            }
            urlRequest.setValue("text/event-stream", forHTTPHeaderField: "Accept")
            if !hasContentType {
                urlRequest.setValue("application/json", forHTTPHeaderField: "Content-Type")
            }
            urlRequest.setValue("no-cache", forHTTPHeaderField: "Cache-Control")
            if !hasAuthOverride, let bearer = resolvedAuth.token {
                urlRequest.setValue("Bearer \(bearer)", forHTTPHeaderField: "Authorization")
            }
            if forwardBookmarks, !hasBookmarkHeader, let currentBookmark = sessionBox.bookmark(forScope: scope) {
                urlRequest.setValue(currentBookmark, forHTTPHeaderField: "X-TerraScale-Bookmark")
            }

            let (stream, cancel) = startEventStreamTask(urlRequest, idleTimeout: interval)
            var iterator = stream.makeAsyncIterator()
            let first: EventStreamPart?
            do {
                first = try await iterator.next()
            } catch {
                cancel()
                throw mapEventStreamError(error)
            }
            if Task.isCancelled || sessionBox.revision != startRevision {
                cancel()
                throw TerraScaleError(kind: .aborted, code: "aborted", message: "Request was aborted.")
            }
            guard case .response(let status, let responseHeaders)? = first else {
                cancel()
                throw TerraScaleError(
                    kind: .network,
                    code: "stream_ended",
                    message: "The live stream ended before a response was received."
                )
            }
            if let observed = responseHeaders[terraScaleBookmarkHeader] {
                sessionBox.observeBookmark(observed, scope: scope, expectedRevision: startRevision)
            }
            if (200..<300).contains(status) {
                let contentType = responseHeaders["content-type"]?.lowercased() ?? ""
                guard contentType.contains("text/event-stream") else {
                    cancel()
                    throw TerraScaleError(
                        kind: .parse,
                        code: "invalid_event_stream",
                        message: "Expected a text/event-stream response from the live endpoint.",
                        status: status
                    )
                }
                return EventStreamConnection(iterator: iterator, cancel: cancel)
            }

            var body = Data()
            do {
                while body.count < maxEventStreamErrorBodyBytes, let part = try await iterator.next() {
                    if case .data(let chunk) = part {
                        body.append(chunk)
                    }
                }
            } catch {
                body.removeAll()
            }
            cancel()
            let error = parseHTTPError(status: status, headers: responseHeaders, bodyData: body)
            if status == 401, resolvedAuth.fromProvider, !hasAuthOverride, !refreshed, let source = tokenSource {
                refreshed = true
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
            throw error
        }
    }

    private func startEventStreamTask(
        _ request: URLRequest,
        idleTimeout: TimeInterval
    ) -> (AsyncThrowingStream<EventStreamPart, Error>, @Sendable () -> Void) {
        let (stream, continuation) = AsyncThrowingStream<EventStreamPart, Error>.makeStream()
        let delegate = EventStreamDelegate(continuation: continuation)
        let configuration = session.configuration
        configuration.timeoutIntervalForRequest = idleTimeout
        configuration.timeoutIntervalForResource = eventStreamResourceTimeout
        configuration.requestCachePolicy = .reloadIgnoringLocalCacheData
        let streamSession = URLSession(configuration: configuration, delegate: delegate, delegateQueue: nil)
        let task = streamSession.dataTask(with: request)
        let cancel: @Sendable () -> Void = {
            task.cancel()
            streamSession.invalidateAndCancel()
        }
        continuation.onTermination = { _ in
            cancel()
        }
        task.resume()
        return (stream, cancel)
    }
}
