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
    private var closeCodeValue: Int?
    private var closeReasonValue: String?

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
    private let fd: Int32
    private let lock = NSLock()
    private var buffer = Data()
    private var closed = false

    init(url: URL, authHeader: String?, session: URLSession) throws {
        _ = session
        guard let host = url.host, !host.isEmpty else {
            throw TerraScaleError(kind: .invalid, code: "invalid_url", message: "WebSocket URL is missing a host.")
        }
        let scheme = (url.scheme ?? "ws").lowercased()
        if scheme == "wss" {
            throw TerraScaleError(kind: .invalid, code: "socket_unavailable", message: "TLS WebSocket connections on Linux require a platform TLS transport.")
        }
        let port = url.port ?? 80
        var hints = addrinfo()
        hints.ai_family = AF_UNSPEC
        hints.ai_socktype = Int32(SOCK_STREAM.rawValue)
        var res: UnsafeMutablePointer<addrinfo>?
        let status = getaddrinfo(host, String(port), &hints, &res)
        guard status == 0, let first = res else {
            throw TerraScaleError(kind: .network, code: "socket_closed", message: "Could not resolve host \(host).")
        }
        defer { freeaddrinfo(res) }
        var connectedFd: Int32 = -1
        var cur: UnsafeMutablePointer<addrinfo>? = first
        while let info = cur {
            let candidate = socket(info.pointee.ai_family, info.pointee.ai_socktype, info.pointee.ai_protocol)
            if candidate >= 0 {
                if connect(candidate, info.pointee.ai_addr, info.pointee.ai_addrlen) == 0 {
                    connectedFd = candidate
                    break
                }
                Glibc.close(candidate)
            }
            cur = info.pointee.ai_next
        }
        guard connectedFd >= 0 else {
            throw TerraScaleError(kind: .network, code: "socket_closed", message: "Could not connect to \(host):\(port).")
        }
        self.fd = connectedFd
        var keyBytes = [UInt8](repeating: 0, count: 16)
        for i in 0..<16 { keyBytes[i] = UInt8.random(in: 0...255) }
        let wsKey = Data(keyBytes).base64EncodedString()
        let expectedAccept = Self.sha1Base64(Data((wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").utf8))
        let path = url.path.isEmpty ? "/" : url.path
        let target = url.query.map { "\(path)?\($0)" } ?? path
        let hostHeader = url.port.map { "\(host):\($0)" } ?? host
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
        let reqData = Data(lines.joined(separator: "\r\n").utf8)
        do {
            try writeAll(reqData)
            let sep = Data([13, 10, 13, 10])
            while true {
                if let range = buffer.range(of: sep) {
                    let headData = buffer.subdata(in: buffer.startIndex..<range.lowerBound)
                    buffer.removeSubrange(buffer.startIndex..<range.upperBound)
                    let head = String(data: headData, encoding: .utf8) ?? ""
                    let headLines = head.split(separator: "\r\n", omittingEmptySubsequences: false)
                    let firstLine = headLines.first.map(String.init) ?? ""
                    let parts = firstLine.split(separator: " ")
                    let httpStatus = parts.count >= 2 ? Int(parts[1]) ?? 0 : 0
                    guard httpStatus == 101 else {
                        close(code: 1000, reason: "")
                        throw TerraScaleError(
                            kind: .http,
                            code: httpStatus == 401 ? "unauthorized" : (httpStatus == 403 ? "forbidden" : "websocket_upgrade_failed"),
                            message: "WebSocket upgrade failed with HTTP \(httpStatus).",
                            status: httpStatus > 0 ? httpStatus : nil
                        )
                    }
                    var accept = ""
                    for line in headLines.dropFirst() {
                        if let colon = line.firstIndex(of: ":") {
                            let name = line[..<colon].trimmingCharacters(in: .whitespaces).lowercased()
                            if name == "sec-websocket-accept" {
                                accept = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
                                break
                            }
                        }
                    }
                    guard accept == expectedAccept else {
                        close(code: 1002, reason: "protocol_error")
                        throw TerraScaleError(kind: .network, code: "protocol_error", message: "Invalid Sec-WebSocket-Accept header.")
                    }
                    break
                }
                if !readChunk() {
                    close(code: 1000, reason: "")
                    throw TerraScaleError(kind: .network, code: "socket_closed", message: "Connection closed during WebSocket handshake.")
                }
                if buffer.count > 32768 {
                    close(code: 1002, reason: "")
                    throw TerraScaleError(kind: .network, code: "protocol_error", message: "WebSocket handshake header too large.")
                }
            }
        } catch {
            close(code: 1000, reason: "")
            throw error
        }
    }

    private func isClosed() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        return closed
    }

    func sendText(_ text: String) async throws {
        let frame = encodeFrame(opcode: 0x1, payload: Data(text.utf8))
        guard !isClosed() else {
            throw TerraScaleError(kind: .aborted, code: "socket_closed", message: "The channel socket is closed.")
        }
        try writeAll(frame)
    }

    func receive() async -> (text: String?, closeReason: String?) {
        var frag = Data()
        var inFrag = false
        while true {
            guard let hdr = readExact(2) else {
                return (nil, "")
            }
            let fin = (hdr[0] & 0x80) != 0
            let opcode = hdr[0] & 0x0F
            let masked = (hdr[1] & 0x80) != 0
            var length = UInt64(hdr[1] & 0x7F)
            if length == 126 {
                guard let ext = readExact(2) else { return (nil, "") }
                length = (UInt64(ext[0]) << 8) | UInt64(ext[1])
            } else if length == 127 {
                guard let ext = readExact(8) else { return (nil, "") }
                length = 0
                for b in ext { length = (length << 8) | UInt64(b) }
            }
            let mask = masked ? (readExact(4) ?? []) : []
            var payload = length > 0 ? Data(readExact(Int(length)) ?? []) : Data()
            if masked && mask.count == 4 {
                for i in 0..<payload.count { payload[i] ^= mask[i & 3] }
            }
            if opcode == 0x8 {
                let reason = payload.count > 2 ? (String(data: payload.subdata(in: 2..<payload.count), encoding: .utf8) ?? "") : ""
                return (nil, reason)
            }
            if opcode == 0x9 {
                let pong = encodeFrame(opcode: 0xA, payload: payload.prefix(125))
                try? writeAll(pong)
                continue
            }
            if opcode == 0xA {
                continue
            }
            if opcode == 0x1 {
                if fin {
                    return (String(data: payload, encoding: .utf8) ?? "", nil)
                }
                frag = payload
                inFrag = true
            } else if opcode == 0x0 && inFrag {
                frag.append(payload)
                if fin {
                    inFrag = false
                    return (String(data: frag, encoding: .utf8) ?? "", nil)
                }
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
        var body = Data()
        body.append(UInt8((code >> 8) & 0xFF))
        body.append(UInt8(code & 0xFF))
        body.append(Data(reason.utf8.prefix(123)))
        let frame = encodeFrame(opcode: 0x8, payload: body)
        _ = frame.withUnsafeBytes { raw in
            Glibc.send(fd, raw.baseAddress, frame.count, Int32(MSG_NOSIGNAL))
        }
        _ = shutdown(fd, Int32(SHUT_RDWR))
        _ = Glibc.close(fd)
    }

    private func writeAll(_ data: Data) throws {
        lock.lock()
        defer { lock.unlock() }
        guard !closed else {
            throw TerraScaleError(kind: .aborted, code: "socket_closed", message: "The channel socket is closed.")
        }
        try data.withUnsafeBytes { raw in
            guard let base = raw.baseAddress else { return }
            var sent = 0
            while sent < data.count {
                let n = Glibc.send(fd, base.advanced(by: sent), data.count - sent, Int32(MSG_NOSIGNAL))
                if n <= 0 {
                    throw TerraScaleError(kind: .network, code: "socket_closed", message: "Socket send failed.")
                }
                sent += n
            }
        }
    }

    private func readChunk() -> Bool {
        var tmp = [UInt8](repeating: 0, count: 4096)
        let n = Glibc.recv(fd, &tmp, tmp.count, 0)
        if n <= 0 { return false }
        buffer.append(contentsOf: tmp.prefix(n))
        return true
    }

    private func readExact(_ count: Int) -> [UInt8]? {
        while buffer.count < count {
            if !readChunk() { return nil }
        }
        let slice = Array(buffer.prefix(count))
        buffer.removeFirst(count)
        return slice
    }

    private func encodeFrame(opcode: UInt8, payload: Data) -> Data {
        var out = Data()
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
        var mask = [UInt8](repeating: 0, count: 4)
        for i in 0..<4 { mask[i] = UInt8.random(in: 0...255) }
        out.append(contentsOf: mask)
        var i = 0
        for byte in payload {
            out.append(byte ^ mask[i & 3])
            i += 1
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
