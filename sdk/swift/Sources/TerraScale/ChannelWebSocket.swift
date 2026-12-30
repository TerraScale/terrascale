import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
#if canImport(Glibc)
import Glibc
#endif

final class ChannelPlatformSocket: @unchecked Sendable {
    #if canImport(Darwin)
    private let task: URLSessionWebSocketTask
    private let lock = NSLock()
    private var closed = false

    static func connect(url: URL, authHeader: String?, session: URLSession) async throws -> ChannelPlatformSocket {
        try ChannelPlatformSocket(url: url, authHeader: authHeader, session: session)
    }

    init(url: URL, authHeader: String?, session: URLSession) throws {
        var req = URLRequest(url: url)
        if let authHeader, !authHeader.isEmpty {
            req.setValue(authHeader, forHTTPHeaderField: "Authorization")
        }
        self.task = session.webSocketTask(with: req)
        self.task.resume()
    }

    func sendText(_ text: String) async throws {
        try await task.send(.string(text))
    }

    func receive() async -> (text: String?, closeReason: String?) {
        while true {
            do {
                let message = try await task.receive()
                switch message {
                case let .string(text):
                    return (text, nil)
                case let .data(data):
                    if let text = String(data: data, encoding: .utf8) {
                        return (text, nil)
                    }
                @unknown default:
                    continue
                }
            } catch {
                let reasonBytes = task.closeReason ?? Data()
                let reason = String(data: reasonBytes, encoding: .utf8) ?? ""
                return (nil, reason)
            }
        }
    }

    func close(code: Int = 1000, reason: String = "closed") {
        lock.lock()
        if closed {
            lock.unlock()
            return
        }
        closed = true
        lock.unlock()
        let wsCode = URLSessionWebSocketTask.CloseCode(rawValue: code) ?? .normalClosure
        task.cancel(with: wsCode, reason: reason.data(using: .utf8))
    }
    #else
    private let id: UInt64
    private let lock = NSLock()
    private var closed = false

    static func connect(url: URL, authHeader: String?, session: URLSession) async throws -> ChannelPlatformSocket {
        _ = session
        guard let host = url.host, !host.isEmpty else {
            throw TerraScaleError(kind: .invalid, code: "invalid_url", message: "WebSocket URL is missing a host.")
        }
        let scheme = (url.scheme ?? "ws").lowercased()
        let isTls: Bool
        let defaultPort: Int
        if scheme == "wss" {
            isTls = true
            defaultPort = 443
        } else if scheme == "ws" {
            isTls = false
            defaultPort = 80
        } else {
            throw TerraScaleError(kind: .invalid, code: "invalid_url", message: "Unsupported WebSocket scheme \(scheme).")
        }
        if isTls && OpenSslTlsLibrary.shared == nil {
            throw TerraScaleError(
                kind: .invalid,
                code: "socket_unavailable",
                message: "TLS WebSocket connections on Linux require libssl.so.3 (OpenSSL) on the system library path; use HTTP broadcast and server-sent events when OpenSSL is unavailable."
            )
        }
        let socketId = ChannelIoReactor.shared.nextId()
        let platformSocket = ChannelPlatformSocket(id: socketId)
        var keyBytes = [UInt8](repeating: 0, count: 16)
        for i in 0..<16 { keyBytes[i] = UInt8.random(in: 0...255) }
        let wsKey = Data(keyBytes).base64EncodedString()
        let expectedAccept = Self.sha1Base64(Data((wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").utf8))
        let parts = URLComponents(url: url, resolvingAgainstBaseURL: false)
        let path = parts.map { $0.percentEncodedPath.isEmpty ? "/" : $0.percentEncodedPath } ?? "/"
        let target = parts?.percentEncodedQuery.map { "\(path)?\($0)" } ?? path
        let hostName = host.contains(":") ? "[\(host)]" : host
        let hostHeader = url.port.map { "\(hostName):\($0)" } ?? hostName
        if let authHeader, authHeader.unicodeScalars.contains(where: { $0.value < 32 || $0.value == 127 }) {
            throw TerraScaleError(kind: .invalid, code: "invalid_token", message: "The credential contains characters that a header cannot carry.")
        }
        var lines = [
            "GET \(target) HTTP/1.1",
            "Host: \(hostHeader)",
            "Connection: Upgrade",
            "Upgrade: websocket",
            "Sec-WebSocket-Version: 13",
            "Sec-WebSocket-Key: \(wsKey)",
        ]
        if let authHeader, !authHeader.isEmpty {
            lines.append("Authorization: \(authHeader)")
        }
        lines.append("")
        lines.append("")
        let port = url.port ?? defaultPort
        let connectedFd = try await resolveAndConnectNonBlocking(host: host, port: port)
        let requestBytes = Array(lines.joined(separator: "\r\n").utf8)
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            ChannelIoReactor.shared.register(
                id: socketId,
                fd: connectedFd,
                host: host,
                isTls: isTls,
                requestBytes: requestBytes,
                expectedAccept: expectedAccept,
                openCont: cont
            )
        }
        return platformSocket
    }

    private init(id: UInt64) {
        self.id = id
    }

    deinit {
        close()
    }

    private func markClosed() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if closed { return false }
        closed = true
        return true
    }

    private func isClosed() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return closed
    }

    func sendText(_ text: String) async throws {
        guard !isClosed() else {
            throw TerraScaleError(kind: .aborted, code: "socket_closed", message: "The channel socket is closed.")
        }
        let frame = Self.encodeFrame(opcode: 0x1, payload: Array(text.utf8))
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            ChannelIoReactor.shared.send(id: id, frame: frame, cont: cont)
        }
    }

    func receive() async -> (text: String?, closeReason: String?) {
        await withCheckedContinuation { (cont: CheckedContinuation<(String?, String?), Never>) in
            ChannelIoReactor.shared.receive(id: id, cont: cont)
        }
    }

    func close(code: Int = 1000, reason: String = "closed") {
        guard markClosed() else { return }
        var body: [UInt8] = [UInt8((code >> 8) & 0xFF), UInt8(code & 0xFF)]
        body.append(contentsOf: Array(reason.utf8.prefix(123)))
        let frame = Self.encodeFrame(opcode: 0x8, payload: body)
        ChannelIoReactor.shared.close(id: id, closeFrame: frame, reason: reason)
    }

    private static func resolveAndConnectNonBlocking(host: String, port: Int) async throws -> Int32 {
        try await withCheckedThrowingContinuation { cont in
            DispatchQueue.global(qos: .utility).async {
                var hints = addrinfo()
                hints.ai_family = AF_UNSPEC
                hints.ai_socktype = Int32(SOCK_STREAM.rawValue)
                var res: UnsafeMutablePointer<addrinfo>?
                let status = getaddrinfo(host, String(port), &hints, &res)
                guard status == 0, let first = res else {
                    cont.resume(throwing: TerraScaleError(kind: .network, code: "socket_closed", message: "Could not resolve host \(host)."))
                    return
                }
                defer { freeaddrinfo(res) }
                var cur: UnsafeMutablePointer<addrinfo>? = first
                while let info = cur {
                    cur = info.pointee.ai_next
                    let fd = socket(info.pointee.ai_family, info.pointee.ai_socktype, info.pointee.ai_protocol)
                    if fd >= 0 {
                        let flags = fcntl(fd, F_GETFL, 0)
                        if flags >= 0 {
                            _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
                        }
                        _ = fcntl(fd, F_SETFD, FD_CLOEXEC)
                        let rc = Glibc.connect(fd, info.pointee.ai_addr, info.pointee.ai_addrlen)
                        if rc == 0 || (rc < 0 && errno == EINPROGRESS && isConnected(fd, waitMs: 5_000)) {
                            cont.resume(returning: fd)
                            return
                        }
                        _ = Glibc.close(fd)
                    }
                }
                cont.resume(throwing: TerraScaleError(kind: .network, code: "socket_closed", message: "Could not connect to \(host):\(port)."))
            }
        }
    }

    private static func isConnected(_ fd: Int32, waitMs: Int32) -> Bool {
        var waiting = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
        guard poll(&waiting, 1, waitMs) == 1 else { return false }
        var failure: Int32 = 0
        var size = socklen_t(MemoryLayout<Int32>.size)
        return getsockopt(fd, SOL_SOCKET, SO_ERROR, &failure, &size) == 0 && failure == 0
    }

    static func encodeFrame(opcode: UInt8, payload: [UInt8]) -> [UInt8] {
        var out: [UInt8] = []
        out.reserveCapacity(payload.count + 14)
        out.append(0x80 | opcode)
        let len = payload.count
        if len <= 125 {
            out.append(0x80 | UInt8(len))
        } else if len <= 65535 {
            out.append(0x80 | 126)
            out.append(UInt8((len >> 8) & 0xFF))
            out.append(UInt8(len & 0xFF))
        } else {
            out.append(0x80 | 127)
            for shift in stride(from: 56, through: 0, by: -8) {
                out.append(UInt8((UInt64(len) >> UInt64(shift)) & 0xFF))
            }
        }
        let m0 = UInt8.random(in: 0...255)
        let m1 = UInt8.random(in: 0...255)
        let m2 = UInt8.random(in: 0...255)
        let m3 = UInt8.random(in: 0...255)
        out.append(m0)
        out.append(m1)
        out.append(m2)
        out.append(m3)
        let mask: [UInt8] = [m0, m1, m2, m3]
        for i in 0..<len {
            out.append(payload[i] ^ mask[i & 3])
        }
        return out
    }

    private static func sha1Base64(_ input: Data) -> String {
        var bytes = [UInt8](input)
        let bitLen = UInt64(bytes.count) &* 8
        bytes.append(0x80)
        while bytes.count % 64 != 56 { bytes.append(0) }
        for shift in stride(from: 56, through: 0, by: -8) {
            bytes.append(UInt8((bitLen >> UInt64(shift)) & 0xFF))
        }
        var h0: UInt32 = 0x67452301
        var h1: UInt32 = 0xEFCDAB89
        var h2: UInt32 = 0x98BADCFE
        var h3: UInt32 = 0x10325476
        var h4: UInt32 = 0xC3D2E1F0
        var w = [UInt32](repeating: 0, count: 80)
        func rotl(_ x: UInt32, _ n: UInt32) -> UInt32 { (x << n) | (x >> (32 - n)) }
        var offset = 0
        while offset < bytes.count {
            for i in 0..<16 {
                let j = offset + i * 4
                w[i] = (UInt32(bytes[j]) << 24) | (UInt32(bytes[j + 1]) << 16) | (UInt32(bytes[j + 2]) << 8) | UInt32(bytes[j + 3])
            }
            for i in 16..<80 { w[i] = rotl(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1) }
            var a = h0, b = h1, c = h2, d = h3, e = h4
            for i in 0..<80 {
                let (f, k): (UInt32, UInt32)
                if i < 20 { f = (b & c) | ((~b) & d); k = 0x5A827999 }
                else if i < 40 { f = b ^ c ^ d; k = 0x6ED9EBA1 }
                else if i < 60 { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDC }
                else { f = b ^ c ^ d; k = 0xCA62C1D6 }
                let tmp = rotl(a, 5) &+ f &+ e &+ k &+ w[i]
                e = d; d = c; c = rotl(b, 30); b = a; a = tmp
            }
            h0 = h0 &+ a; h1 = h1 &+ b; h2 = h2 &+ c; h3 = h3 &+ d; h4 = h4 &+ e
            offset += 64
        }
        var digest = Data()
        for h in [h0, h1, h2, h3, h4] {
            digest.append(UInt8((h >> 24) & 0xFF))
            digest.append(UInt8((h >> 16) & 0xFF))
            digest.append(UInt8((h >> 8) & 0xFF))
            digest.append(UInt8(h & 0xFF))
        }
        return digest.base64EncodedString()
    }
    #endif
}
