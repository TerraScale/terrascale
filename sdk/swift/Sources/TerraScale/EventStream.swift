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
    let data: Data
}

struct SSEParser {
    private let maxEventBytes: Int
    private var buffer = Data()
    private var readOffset = 0
    private var lastWasCR = false
    private var eventName = ""
    private var dataBuffer = Data()
    private var hasData = false
    private(set) var retryMs: Int?

    init(maxEventBytes: Int) {
        self.maxEventBytes = max(1, maxEventBytes)
    }

    mutating func feed(_ chunk: Data) throws -> [SSEEvent] {
        guard !chunk.isEmpty else {
            return []
        }
        var events: [SSEEvent] = []
        let limit = maxEventBytes
        if readOffset >= buffer.count {
            buffer.removeAll(keepingCapacity: true)
            readOffset = 0
            let consumed = try chunk.withUnsafeBytes { raw -> Int in
                try Self.consumeBytes(
                    raw,
                    start: 0,
                    maxEventBytes: limit,
                    lastWasCR: &lastWasCR,
                    eventName: &eventName,
                    dataBuffer: &dataBuffer,
                    hasData: &hasData,
                    retryMs: &retryMs,
                    events: &events
                )
            }
            if consumed < chunk.count {
                let remaining = chunk.count - consumed
                if remaining + pendingDataBytes() > limit {
                    throw Self.eventTooLargeError(maxEventBytes: limit)
                }
                buffer.append(chunk.suffix(remaining))
            }
            return events
        }
        buffer.append(chunk)
        let currentOffset = readOffset
        let newOffset = try buffer.withUnsafeBytes { raw -> Int in
            try Self.consumeBytes(
                raw,
                start: currentOffset,
                maxEventBytes: limit,
                lastWasCR: &lastWasCR,
                eventName: &eventName,
                dataBuffer: &dataBuffer,
                hasData: &hasData,
                retryMs: &retryMs,
                events: &events
            )
        }
        readOffset = newOffset
        if readOffset >= buffer.count {
            buffer.removeAll(keepingCapacity: true)
            readOffset = 0
        } else {
            if (buffer.count - readOffset) + pendingDataBytes() > limit {
                throw Self.eventTooLargeError(maxEventBytes: limit)
            }
            if readOffset >= buffer.count / 2 {
                buffer.removeSubrange(buffer.startIndex..<(buffer.startIndex + readOffset))
                readOffset = 0
            }
        }
        return events
    }

    private func pendingDataBytes() -> Int {
        hasData ? dataBuffer.count + 1 : 0
    }

    private static func eventTooLargeError(maxEventBytes: Int) -> TerraScaleError {
        TerraScaleError(
            kind: .parse,
            code: "event_too_large",
            message: "A live stream event exceeded \(maxEventBytes) bytes."
        )
    }

    private static func consumeBytes(
        _ raw: UnsafeRawBufferPointer,
        start: Int,
        maxEventBytes: Int,
        lastWasCR: inout Bool,
        eventName: inout String,
        dataBuffer: inout Data,
        hasData: inout Bool,
        retryMs: inout Int?,
        events: inout [SSEEvent]
    ) throws -> Int {
        let count = raw.count
        var lineStart = start
        var index = start
        while index < count {
            let byte = raw[index]
            if byte == 0x0A {
                if lastWasCR {
                    lastWasCR = false
                    lineStart = index + 1
                    index += 1
                    continue
                }
                let lineLen = index - lineStart
                if lineLen + (hasData ? dataBuffer.count + 1 : 0) > maxEventBytes {
                    throw eventTooLargeError(maxEventBytes: maxEventBytes)
                }
                if let event = processLine(
                    raw,
                    start: lineStart,
                    end: index,
                    eventName: &eventName,
                    dataBuffer: &dataBuffer,
                    hasData: &hasData,
                    retryMs: &retryMs
                ) {
                    events.append(event)
                }
                lineStart = index + 1
            } else if byte == 0x0D {
                lastWasCR = true
                let lineLen = index - lineStart
                if lineLen + (hasData ? dataBuffer.count + 1 : 0) > maxEventBytes {
                    throw eventTooLargeError(maxEventBytes: maxEventBytes)
                }
                if let event = processLine(
                    raw,
                    start: lineStart,
                    end: index,
                    eventName: &eventName,
                    dataBuffer: &dataBuffer,
                    hasData: &hasData,
                    retryMs: &retryMs
                ) {
                    events.append(event)
                }
                lineStart = index + 1
            } else {
                lastWasCR = false
                if (index - lineStart + 1) + (hasData ? dataBuffer.count + 1 : 0) > maxEventBytes {
                    throw eventTooLargeError(maxEventBytes: maxEventBytes)
                }
            }
            index += 1
        }
        return lineStart
    }

    private static func processLine(
        _ raw: UnsafeRawBufferPointer,
        start: Int,
        end: Int,
        eventName: inout String,
        dataBuffer: inout Data,
        hasData: inout Bool,
        retryMs: inout Int?
    ) -> SSEEvent? {
        if start == end {
            defer {
                eventName = ""
                dataBuffer.removeAll(keepingCapacity: true)
                hasData = false
            }
            guard hasData else {
                return nil
            }
            return SSEEvent(
                name: eventName.isEmpty ? "message" : eventName,
                data: dataBuffer
            )
        }
        if raw[start] == 0x3A {
            return nil
        }
        var colon = start
        while colon < end && raw[colon] != 0x3A {
            colon += 1
        }
        let fieldLen = colon - start
        let valStart: Int
        if colon < end {
            let afterColon = colon + 1
            valStart = (afterColon < end && raw[afterColon] == 0x20) ? (afterColon + 1) : afterColon
        } else {
            valStart = end
        }
        if fieldLen == 4
            && raw[start] == 0x64
            && raw[start + 1] == 0x61
            && raw[start + 2] == 0x74
            && raw[start + 3] == 0x61 {
            if hasData {
                dataBuffer.append(0x0A)
            }
            if valStart < end, let base = raw.baseAddress {
                dataBuffer.append(base.advanced(by: valStart).assumingMemoryBound(to: UInt8.self), count: end - valStart)
            }
            hasData = true
        } else if fieldLen == 5
            && raw[start] == 0x65
            && raw[start + 1] == 0x76
            && raw[start + 2] == 0x65
            && raw[start + 3] == 0x6E
            && raw[start + 4] == 0x74 {
            let valLen = end - valStart
            if valLen == 4
                && raw[valStart] == 0x6C
                && raw[valStart + 1] == 0x69
                && raw[valStart + 2] == 0x76
                && raw[valStart + 3] == 0x65 {
                eventName = "live"
            } else {
                eventName = String(decoding: UnsafeRawBufferPointer(rebasing: raw[valStart..<end]), as: UTF8.self)
            }
        } else if fieldLen == 5
            && raw[start] == 0x72
            && raw[start + 1] == 0x65
            && raw[start + 2] == 0x74
            && raw[start + 3] == 0x72
            && raw[start + 4] == 0x79 {
            var parsed = 0
            var valid = valStart < end
            var idx = valStart
            while idx < end {
                let digit = raw[idx] &- 48
                if digit > 9 {
                    valid = false
                    break
                }
                let (mul, mOverflow) = parsed.multipliedReportingOverflow(by: 10)
                if mOverflow {
                    valid = false
                    break
                }
                let (sum, aOverflow) = mul.addingReportingOverflow(Int(digit))
                if aOverflow {
                    valid = false
                    break
                }
                parsed = sum
                idx += 1
            }
            if valid {
                retryMs = parsed
            }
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
        let hasExtra = extra?.isEmpty == false
        let requestHeaders = hasExtra ? try mergeHeaders(base: defaultHeaders, extra: extra) : defaultHeaders
        let hasAuthOverride = hasExtra ? hasHeader(requestHeaders, lowerName: "authorization") : hasDefaultAuth
        let hasContentType = hasExtra ? hasHeader(requestHeaders, lowerName: "content-type") : hasDefaultContentType
        let hasBookmarkHeader = hasExtra ? hasHeader(requestHeaders, lowerName: terraScaleBookmarkHeader) : hasDefaultBookmark
        let url = try buildRequestURL(baseURL: baseURL, path: path, query: [])
        let scope = bookmarkScope(path)
        let interval = idleTimeout > 0 && idleTimeout.isFinite ? idleTimeout : eventStreamResourceTimeout
        let wantBookmark = forwardBookmarks && !hasBookmarkHeader
        let startRevision = expectedRevision ?? sessionBox.revision
        var refreshed = false
        var renewedToken: String?

        while true {
            let snap = sessionBox.snapshot(forScope: scope, wantBookmark: wantBookmark)
            if Task.isCancelled || snap.revision != startRevision {
                throw TerraScaleError(kind: .aborted, code: "aborted", message: "Request was aborted.")
            }
            let resolvedToken: String?
            let resolvedBearerHeader: String?
            let resolvedFromProvider: Bool
            if renewedToken == nil, let staticToken = snap.token, !staticToken.isEmpty {
                if !snap.tokenValid {
                    throw TerraScaleError(
                        kind: .invalid,
                        code: "invalid_request",
                        message: "The supplied token is not a valid HTTP header value; the request was not sent."
                    )
                }
                resolvedToken = staticToken
                resolvedBearerHeader = snap.bearerHeader
                resolvedFromProvider = false
            } else {
                let auth = try await resolveToken(renewedToken: renewedToken)
                if let bearer = auth.token, !isValidHeaderValue(bearer) {
                    throw TerraScaleError(
                        kind: auth.fromProvider ? .network : .invalid,
                        code: auth.fromProvider ? "token_unavailable" : "invalid_request",
                        message: auth.fromProvider
                            ? "The token provider returned a token that is not a valid HTTP header value."
                            : "The supplied token is not a valid HTTP header value; the request was not sent."
                    )
                }
                resolvedToken = auth.token
                resolvedBearerHeader = auth.token.map { "Bearer \($0)" }
                resolvedFromProvider = auth.fromProvider
            }
            var urlRequest = URLRequest(url: url)
            urlRequest.httpMethod = "POST"
            urlRequest.timeoutInterval = interval
            urlRequest.httpBody = bodyData
            for (name, value) in requestHeaders where !equalsIgnoreCaseASCII(name, "accept") {
                urlRequest.setValue(value, forHTTPHeaderField: name)
            }
            urlRequest.setValue("text/event-stream", forHTTPHeaderField: "Accept")
            if !hasContentType {
                urlRequest.setValue("application/json", forHTTPHeaderField: "Content-Type")
            }
            urlRequest.setValue("no-cache", forHTTPHeaderField: "Cache-Control")
            if !hasAuthOverride, let resolvedBearerHeader {
                urlRequest.setValue(resolvedBearerHeader, forHTTPHeaderField: "Authorization")
            }
            if let currentBookmark = snap.bookmark {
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
            if status == 401, resolvedFromProvider, !hasAuthOverride, !refreshed, let source = tokenSource {
                refreshed = true
                let latest = await source.last
                let next: String?
                if let latest, latest != resolvedToken {
                    next = latest
                } else {
                    next = try? await source.refresh()
                }
                if let next, !next.isEmpty, next != resolvedToken {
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
