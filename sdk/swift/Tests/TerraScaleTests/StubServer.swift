import Foundation
#if canImport(Glibc)
import Glibc
#elseif canImport(Musl)
import Musl
#else
import Darwin
#endif

struct StubRequest: Sendable {
    let method: String
    let path: String
    let headers: [String: String]
    let body: Data

    var json: [String: Any] {
        (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] ?? [:]
    }
}

struct StubResponse: Sendable {
    var status = 200
    var headers: [String: String] = [:]
    var body = "{}"
    var delay: TimeInterval = 0

    static func document(_ id: String, bookmark: String? = nil) -> StubResponse {
        var response = StubResponse()
        response.body = #"{"id":"\#(id)","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"n":1}}"#
        if let bookmark {
            response.headers["X-TerraScale-Bookmark"] = bookmark
        }
        return response
    }

    static func failure(_ status: Int, code: String, headers: [String: String] = [:]) -> StubResponse {
        StubResponse(status: status, headers: headers, body: #"{"code":"\#(code)","message":"stub \#(code)"}"#)
    }
}

struct StubServerError: Error {
    let step: String
    let number: Int32
}

final class StubServer: @unchecked Sendable {
    typealias Handler = @Sendable (StubRequest) -> StubResponse

    let port: UInt16
    private let listener: Int32
    private let handler: Handler
    private let lock = NSLock()
    private var recorded: [StubRequest] = []

    var url: String { "http://127.0.0.1:\(port)" }

    var requests: [StubRequest] {
        lock.lock()
        defer { lock.unlock() }
        return recorded
    }

    init(_ handler: @escaping Handler) throws {
        self.handler = handler
        #if canImport(Glibc)
        let kind = Int32(SOCK_STREAM.rawValue)
        #else
        let kind = SOCK_STREAM
        #endif
        let descriptor = socket(AF_INET, kind, 0)
        guard descriptor >= 0 else {
            throw StubServerError(step: "socket", number: errno)
        }
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_addr.s_addr = UInt32(0x7F00_0001).bigEndian
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let ready = withUnsafeMutablePointer(to: &address) { pointer in
            pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) { generic in
                bind(descriptor, generic, length) == 0 && listen(descriptor, 64) == 0
                    && getsockname(descriptor, generic, &length) == 0
            }
        }
        guard ready else {
            let number = errno
            _ = close(descriptor)
            throw StubServerError(step: "bind", number: number)
        }
        listener = descriptor
        port = UInt16(bigEndian: address.sin_port)
        let thread = Thread { [weak self] in
            while true {
                let connection = accept(descriptor, nil, nil)
                guard connection >= 0 else {
                    return
                }
                guard let self else {
                    _ = close(connection)
                    return
                }
                Thread.detachNewThread { self.serve(connection) }
            }
        }
        thread.start()
    }

    func stop() {
        _ = shutdown(listener, Int32(2))
        _ = close(listener)
    }

    private func serve(_ connection: Int32) {
        defer { _ = close(connection) }
        #if !canImport(Glibc) && !canImport(Musl)
        var enabled: Int32 = 1
        setsockopt(connection, SOL_SOCKET, SO_NOSIGPIPE, &enabled, socklen_t(MemoryLayout<Int32>.size))
        #endif
        guard let request = readRequest(connection) else {
            return
        }
        lock.lock()
        recorded.append(request)
        lock.unlock()
        let response = handler(request)
        if response.delay > 0 {
            Thread.sleep(forTimeInterval: response.delay)
        }
        let body = Data(response.body.utf8)
        var head = "HTTP/1.1 \(response.status) Stub\r\nContent-Length: \(body.count)\r\nConnection: close\r\n"
        let headers = ["Content-Type": "application/json"].merging(response.headers) { _, given in given }
        for (name, value) in headers {
            head += "\(name): \(value)\r\n"
        }
        write(Data((head + "\r\n").utf8) + body, to: connection)
    }

    private func write(_ data: Data, to connection: Int32) {
        #if canImport(Glibc) || canImport(Musl)
        let flags = Int32(MSG_NOSIGNAL)
        #else
        let flags: Int32 = 0
        #endif
        data.withUnsafeBytes { bytes in
            var sent = 0
            while sent < bytes.count {
                let count = send(connection, bytes.baseAddress! + sent, bytes.count - sent, flags)
                guard count > 0 else {
                    return
                }
                sent += count
            }
        }
    }

    private func readRequest(_ connection: Int32) -> StubRequest? {
        let separator = Data("\r\n\r\n".utf8)
        var data = Data()
        while true {
            if let end = data.range(of: separator) {
                let head = String(decoding: data[..<end.lowerBound], as: UTF8.self).components(separatedBy: "\r\n")
                let start = head[0].split(separator: " ")
                guard start.count == 3 else {
                    return nil
                }
                var headers: [String: String] = [:]
                for line in head.dropFirst() {
                    if let colon = line.firstIndex(of: ":") {
                        headers[line[..<colon].lowercased()] = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
                    }
                }
                let body = data[end.upperBound...]
                if body.count >= Int(headers["content-length"] ?? "0") ?? 0 {
                    return StubRequest(method: String(start[0]), path: String(start[1]), headers: headers, body: Data(body))
                }
            }
            var buffer = [UInt8](repeating: 0, count: 65_536)
            let count = recv(connection, &buffer, buffer.count, 0)
            guard count > 0 else {
                return nil
            }
            data.append(contentsOf: buffer[..<count])
        }
    }
}
