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
        let port = url.port ?? defaultPort
        let connectedFd = try await resolveAndConnectNonBlocking(host: host, port: port)
        let socketId = ChannelIoReactor.shared.nextId()
        let platformSocket = ChannelPlatformSocket(id: socketId)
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
                    let fd = socket(info.pointee.ai_family, info.pointee.ai_socktype, info.pointee.ai_protocol)
                    if fd >= 0 {
                        let flags = fcntl(fd, F_GETFL, 0)
                        if flags >= 0 {
                            _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
                        }
                        _ = fcntl(fd, F_SETFD, FD_CLOEXEC)
                        let rc = Glibc.connect(fd, info.pointee.ai_addr, info.pointee.ai_addrlen)
                        if rc == 0 || (rc < 0 && errno == EINPROGRESS) {
                            cont.resume(returning: fd)
                            return
                        }
                        Glibc.close(fd)
                    }
                    cur = info.pointee.ai_next
                }
                cont.resume(throwing: TerraScaleError(kind: .network, code: "socket_closed", message: "Could not connect to \(host):\(port)."))
            }
        }
    }

    fileprivate static func encodeFrame(opcode: UInt8, payload: [UInt8]) -> [UInt8] {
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

#if !canImport(Darwin)
private final class OpenSslTlsLibrary: @unchecked Sendable {
    static let shared: OpenSslTlsLibrary? = OpenSslTlsLibrary()

    typealias TlsClientMethodFn = @convention(c) () -> OpaquePointer?
    typealias SslCtxNewFn = @convention(c) (OpaquePointer?) -> OpaquePointer?
    typealias SslCtxSetVerifyFn = @convention(c) (OpaquePointer?, Int32, UnsafeMutableRawPointer?) -> Void
    typealias SslCtxSetDefaultVerifyPathsFn = @convention(c) (OpaquePointer?) -> Int32
    typealias SslCtxLoadVerifyLocationsFn = @convention(c) (OpaquePointer?, UnsafePointer<CChar>?, UnsafePointer<CChar>?) -> Int32
    typealias SslNewFn = @convention(c) (OpaquePointer?) -> OpaquePointer?
    typealias SslFreeFn = @convention(c) (OpaquePointer?) -> Void
    typealias SslSetBioFn = @convention(c) (OpaquePointer?, OpaquePointer?, OpaquePointer?) -> Void
    typealias SslCtrlFn = @convention(c) (OpaquePointer?, Int32, Int, UnsafeMutableRawPointer?) -> Int
    typealias SslSet1HostFn = @convention(c) (OpaquePointer?, UnsafePointer<CChar>?) -> Int32
    typealias SslGet0ParamFn = @convention(c) (OpaquePointer?) -> OpaquePointer?
    typealias SslConnectFn = @convention(c) (OpaquePointer?) -> Int32
    typealias SslReadFn = @convention(c) (OpaquePointer?, UnsafeMutableRawPointer?, Int32) -> Int32
    typealias SslWriteFn = @convention(c) (OpaquePointer?, UnsafeRawPointer?, Int32) -> Int32
    typealias SslShutdownFn = @convention(c) (OpaquePointer?) -> Int32
    typealias SslGetErrorFn = @convention(c) (OpaquePointer?, Int32) -> Int32
    typealias SslGetVerifyResultFn = @convention(c) (OpaquePointer?) -> Int
    typealias BioSMemFn = @convention(c) () -> OpaquePointer?
    typealias BioNewFn = @convention(c) (OpaquePointer?) -> OpaquePointer?
    typealias BioWriteFn = @convention(c) (OpaquePointer?, UnsafeRawPointer?, Int32) -> Int32
    typealias BioReadFn = @convention(c) (OpaquePointer?, UnsafeMutableRawPointer?, Int32) -> Int32
    typealias BioCtrlPendingFn = @convention(c) (OpaquePointer?) -> Int
    typealias X509VerifyParamSet1IpAscFn = @convention(c) (OpaquePointer?, UnsafePointer<CChar>?) -> Int32

    private let sslHandle: UnsafeMutableRawPointer
    private let cryptoHandle: UnsafeMutableRawPointer
    let ctx: OpaquePointer
    let sslNew: SslNewFn
    let sslFree: SslFreeFn
    let sslSetBio: SslSetBioFn
    let sslCtrl: SslCtrlFn
    let sslSet1Host: SslSet1HostFn
    let sslGet0Param: SslGet0ParamFn
    let sslConnect: SslConnectFn
    let sslRead: SslReadFn
    let sslWrite: SslWriteFn
    let sslShutdown: SslShutdownFn
    let sslGetError: SslGetErrorFn
    let sslGetVerifyResult: SslGetVerifyResultFn
    let bioSMem: BioSMemFn
    let bioNew: BioNewFn
    let bioWrite: BioWriteFn
    let bioRead: BioReadFn
    let bioCtrlPending: BioCtrlPendingFn
    let set1IpAsc: X509VerifyParamSet1IpAscFn

    private static func openFirst(_ names: [String]) -> UnsafeMutableRawPointer? {
        for name in names {
            if let handle = dlopen(name, RTLD_LAZY | RTLD_LOCAL) {
                return handle
            }
        }
        return nil
    }

    private static func load<T>(_ handle: UnsafeMutableRawPointer, _ name: String, as _: T.Type) -> T? {
        guard let sym = dlsym(handle, name) else { return nil }
        return unsafeBitCast(sym, to: T.self)
    }

    private init?() {
        guard let ssl = Self.openFirst(["libssl.so.3", "libssl.so", "libssl.so.1.1"]),
              let crypto = Self.openFirst(["libcrypto.so.3", "libcrypto.so", "libcrypto.so.1.1"]) else {
            return nil
        }
        self.sslHandle = ssl
        self.cryptoHandle = crypto
        guard let tlsClientMethod = Self.load(ssl, "TLS_client_method", as: TlsClientMethodFn.self),
              let sslCtxNew = Self.load(ssl, "SSL_CTX_new", as: SslCtxNewFn.self),
              let sslCtxSetVerify = Self.load(ssl, "SSL_CTX_set_verify", as: SslCtxSetVerifyFn.self),
              let sslCtxSetDefault = Self.load(ssl, "SSL_CTX_set_default_verify_paths", as: SslCtxSetDefaultVerifyPathsFn.self),
              let sslCtxLoadVerify = Self.load(ssl, "SSL_CTX_load_verify_locations", as: SslCtxLoadVerifyLocationsFn.self),
              let sslNew = Self.load(ssl, "SSL_new", as: SslNewFn.self),
              let sslFree = Self.load(ssl, "SSL_free", as: SslFreeFn.self),
              let sslSetBio = Self.load(ssl, "SSL_set_bio", as: SslSetBioFn.self),
              let sslCtrl = Self.load(ssl, "SSL_ctrl", as: SslCtrlFn.self),
              let sslSet1Host = Self.load(ssl, "SSL_set1_host", as: SslSet1HostFn.self),
              let sslGet0Param = Self.load(ssl, "SSL_get0_param", as: SslGet0ParamFn.self),
              let sslConnect = Self.load(ssl, "SSL_connect", as: SslConnectFn.self),
              let sslRead = Self.load(ssl, "SSL_read", as: SslReadFn.self),
              let sslWrite = Self.load(ssl, "SSL_write", as: SslWriteFn.self),
              let sslShutdown = Self.load(ssl, "SSL_shutdown", as: SslShutdownFn.self),
              let sslGetError = Self.load(ssl, "SSL_get_error", as: SslGetErrorFn.self),
              let sslGetVerifyResult = Self.load(ssl, "SSL_get_verify_result", as: SslGetVerifyResultFn.self),
              let bioSMem = Self.load(crypto, "BIO_s_mem", as: BioSMemFn.self),
              let bioNew = Self.load(crypto, "BIO_new", as: BioNewFn.self),
              let bioWrite = Self.load(crypto, "BIO_write", as: BioWriteFn.self),
              let bioRead = Self.load(crypto, "BIO_read", as: BioReadFn.self),
              let bioCtrlPending = Self.load(crypto, "BIO_ctrl_pending", as: BioCtrlPendingFn.self),
              let set1IpAsc = Self.load(crypto, "X509_VERIFY_PARAM_set1_ip_asc", as: X509VerifyParamSet1IpAscFn.self),
              let method = tlsClientMethod(),
              let ctx = sslCtxNew(method) else {
            return nil
        }
        sslCtxSetVerify(ctx, 1, nil)
        _ = sslCtxSetDefault(ctx)
        if let certFile = ProcessInfo.processInfo.environment["SSL_CERT_FILE"], !certFile.isEmpty {
            _ = certFile.withCString { sslCtxLoadVerify(ctx, $0, nil) }
        }
        if let certDir = ProcessInfo.processInfo.environment["SSL_CERT_DIR"], !certDir.isEmpty {
            _ = certDir.withCString { sslCtxLoadVerify(ctx, nil, $0) }
        }
        self.ctx = ctx
        self.sslNew = sslNew
        self.sslFree = sslFree
        self.sslSetBio = sslSetBio
        self.sslCtrl = sslCtrl
        self.sslSet1Host = sslSet1Host
        self.sslGet0Param = sslGet0Param
        self.sslConnect = sslConnect
        self.sslRead = sslRead
        self.sslWrite = sslWrite
        self.sslShutdown = sslShutdown
        self.sslGetError = sslGetError
        self.sslGetVerifyResult = sslGetVerifyResult
        self.bioSMem = bioSMem
        self.bioNew = bioNew
        self.bioWrite = bioWrite
        self.bioRead = bioRead
        self.bioCtrlPending = bioCtrlPending
        self.set1IpAsc = set1IpAsc
    }

    func createSession(host: String) -> (ssl: OpaquePointer, rbio: OpaquePointer, wbio: OpaquePointer)? {
        guard let ssl = sslNew(ctx),
              let rbio = bioNew(bioSMem()),
              let wbio = bioNew(bioSMem()) else {
            return nil
        }
        sslSetBio(ssl, rbio, wbio)
        _ = sslCtrl(ssl, 33, 3, nil)
        var v4 = in_addr()
        var v6 = in6_addr()
        let isIp = host.withCString { ptr in
            inet_pton(AF_INET, ptr, &v4) == 1 || inet_pton(AF_INET6, ptr, &v6) == 1
        }
        let ok = host.withCString { ptr -> Bool in
            if isIp {
                guard let param = sslGet0Param(ssl) else { return false }
                return set1IpAsc(param, ptr) == 1
            }
            _ = sslCtrl(ssl, 55, 0, UnsafeMutableRawPointer(mutating: ptr))
            return sslSet1Host(ssl, ptr) == 1
        }
        guard ok else {
            sslFree(ssl)
            return nil
        }
        return (ssl, rbio, wbio)
    }
}

private enum IoCommand {
    case register(
        id: UInt64,
        fd: Int32,
        host: String,
        isTls: Bool,
        requestBytes: [UInt8],
        expectedAccept: String,
        openCont: CheckedContinuation<Void, Error>
    )
    case send(id: UInt64, frame: [UInt8], cont: CheckedContinuation<Void, Error>)
    case receive(id: UInt64, cont: CheckedContinuation<(String?, String?), Never>)
    case close(id: UInt64, closeFrame: [UInt8], reason: String)
}

private final class IoSession {
    enum Phase {
        case connecting
        case tlsHandshake
        case httpUpgrade
        case open
        case closing
        case closed
    }

    let id: UInt64
    let fd: Int32
    let host: String
    let isTls: Bool
    let requestBytes: [UInt8]
    let expectedAccept: String
    var phase: Phase = .connecting
    var openCont: CheckedContinuation<Void, Error>?
    var ssl: OpaquePointer?
    var rbio: OpaquePointer?
    var wbio: OpaquePointer?
    var rawOut: [UInt8] = []
    var rawOutOffset = 0
    var plainOut: [UInt8] = []
    var plainOutOffset = 0
    var rawIn: [UInt8] = []
    var rawInOffset = 0
    var frag: [UInt8] = []
    var inFrag = false
    var receiveQueue: [(String?, String?)] = []
    var receiveWaiters: [CheckedContinuation<(String?, String?), Never>] = []
    var closeReason = ""

    init(
        id: UInt64,
        fd: Int32,
        host: String,
        isTls: Bool,
        requestBytes: [UInt8],
        expectedAccept: String,
        openCont: CheckedContinuation<Void, Error>
    ) {
        self.id = id
        self.fd = fd
        self.host = host
        self.isTls = isTls
        self.requestBytes = requestBytes
        self.expectedAccept = expectedAccept
        self.openCont = openCont
    }

    var wantsWrite: Bool {
        phase == .connecting || rawOutOffset < rawOut.count || plainOutOffset < plainOut.count
    }

    func appendRawOut(_ bytes: [UInt8]) {
        if rawOutOffset == rawOut.count {
            rawOut.removeAll(keepingCapacity: true)
            rawOutOffset = 0
        }
        rawOut.append(contentsOf: bytes)
    }

    func queuePlainOut(_ bytes: [UInt8]) {
        if isTls {
            if plainOutOffset == plainOut.count {
                plainOut.removeAll(keepingCapacity: true)
                plainOutOffset = 0
            }
            plainOut.append(contentsOf: bytes)
        } else {
            appendRawOut(bytes)
        }
    }

    func deliver(_ item: (String?, String?)) {
        if !receiveWaiters.isEmpty {
            let cont = receiveWaiters.removeFirst()
            cont.resume(returning: item)
        } else {
            receiveQueue.append(item)
        }
    }

    func compactIn() {
        if rawInOffset == rawIn.count {
            rawIn.removeAll(keepingCapacity: true)
            rawInOffset = 0
        } else if rawInOffset > 4096 && rawInOffset * 2 >= rawIn.count {
            rawIn.removeFirst(rawInOffset)
            rawInOffset = 0
        }
    }

    func failOpen(_ error: Error) {
        if let cont = openCont {
            openCont = nil
            cont.resume(throwing: error)
        }
    }

    func succeedOpen() {
        if let cont = openCont {
            openCont = nil
            cont.resume()
        }
    }
}

private final class ChannelIoReactor: @unchecked Sendable {
    static let shared = ChannelIoReactor()

    private let lock = NSLock()
    private var nextSocketId: UInt64 = 1
    private var commands: [IoCommand] = []
    private let wakeReadFd: Int32
    private let wakeWriteFd: Int32
    private var sessions: [UInt64: IoSession] = [:]
    private var byFd: [Int32: IoSession] = [:]

    private init() {
        var fds: [Int32] = [0, 0]
        _ = pipe(&fds)
        for fd in fds {
            let flags = fcntl(fd, F_GETFL, 0)
            if flags >= 0 {
                _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
            }
            _ = fcntl(fd, F_SETFD, FD_CLOEXEC)
        }
        self.wakeReadFd = fds[0]
        self.wakeWriteFd = fds[1]
        var thread = pthread_t()
        let ctx = Unmanaged.passRetained(self).toOpaque()
        _ = pthread_create(&thread, nil, { raw in
            let reactor = Unmanaged<ChannelIoReactor>.fromOpaque(raw!).takeRetainedValue()
            reactor.runLoop()
            return nil
        }, ctx)
        _ = pthread_detach(thread)
    }

    func nextId() -> UInt64 {
        lock.lock()
        defer { lock.unlock() }
        let id = nextSocketId
        nextSocketId &+= 1
        return id
    }

    func register(
        id: UInt64,
        fd: Int32,
        host: String,
        isTls: Bool,
        requestBytes: [UInt8],
        expectedAccept: String,
        openCont: CheckedContinuation<Void, Error>
    ) {
        enqueue(.register(id: id, fd: fd, host: host, isTls: isTls, requestBytes: requestBytes, expectedAccept: expectedAccept, openCont: openCont))
    }

    func send(id: UInt64, frame: [UInt8], cont: CheckedContinuation<Void, Error>) {
        enqueue(.send(id: id, frame: frame, cont: cont))
    }

    func receive(id: UInt64, cont: CheckedContinuation<(String?, String?), Never>) {
        enqueue(.receive(id: id, cont: cont))
    }

    func close(id: UInt64, closeFrame: [UInt8], reason: String) {
        enqueue(.close(id: id, closeFrame: closeFrame, reason: reason))
    }

    private func enqueue(_ cmd: IoCommand) {
        lock.lock()
        commands.append(cmd)
        lock.unlock()
        var b: UInt8 = 1
        _ = Glibc.write(wakeWriteFd, &b, 1)
    }

    private func drainCommands() -> [IoCommand] {
        lock.lock()
        let batch = commands
        commands.removeAll(keepingCapacity: true)
        lock.unlock()
        return batch
    }

    private func runLoop() {
        var tmp = [UInt8](repeating: 0, count: 16384)
        while true {
            var pollFds: [pollfd] = [pollfd(fd: wakeReadFd, events: Int16(POLLIN), revents: 0)]
            pollFds.reserveCapacity(sessions.count + 1)
            for s in sessions.values {
                var ev = Int16(POLLIN | POLLERR | POLLHUP)
                if s.wantsWrite {
                    ev |= Int16(POLLOUT)
                }
                pollFds.append(pollfd(fd: s.fd, events: ev, revents: 0))
            }
            let ready = poll(&pollFds, nfds_t(pollFds.count), -1)
            if ready < 0 {
                if errno == EINTR { continue }
                continue
            }
            if (pollFds[0].revents & Int16(POLLIN)) != 0 {
                while Glibc.read(wakeReadFd, &tmp, tmp.count) > 0 {}
                for cmd in drainCommands() {
                    handleCommand(cmd, scratch: &tmp)
                }
            }
            for i in 1..<pollFds.count {
                let pfd = pollFds[i]
                if pfd.revents == 0 { continue }
                guard let s = byFd[pfd.fd] else { continue }
                handleEvents(s, revents: pfd.revents, scratch: &tmp)
            }
        }
    }

    private func handleCommand(_ cmd: IoCommand, scratch: inout [UInt8]) {
        switch cmd {
        case let .register(id, fd, host, isTls, requestBytes, expectedAccept, openCont):
            let s = IoSession(
                id: id,
                fd: fd,
                host: host,
                isTls: isTls,
                requestBytes: requestBytes,
                expectedAccept: expectedAccept,
                openCont: openCont
            )
            sessions[id] = s
            byFd[fd] = s
        case let .send(id, frame, cont):
            guard let s = sessions[id], s.phase == .open else {
                cont.resume(throwing: TerraScaleError(kind: .aborted, code: "socket_closed", message: "The channel socket is closed."))
                return
            }
            s.queuePlainOut(frame)
            if s.isTls {
                pumpTlsWrite(s)
            }
            flushRawOut(s)
            cont.resume()
        case let .receive(id, cont):
            guard let s = sessions[id] else {
                cont.resume(returning: (nil, ""))
                return
            }
            if !s.receiveQueue.isEmpty {
                cont.resume(returning: s.receiveQueue.removeFirst())
            } else if s.phase == .closed {
                cont.resume(returning: (nil, s.closeReason))
            } else {
                s.receiveWaiters.append(cont)
            }
        case let .close(id, closeFrame, reason):
            guard let s = sessions[id] else { return }
            s.closeReason = reason
            if s.phase == .open {
                s.queuePlainOut(closeFrame)
                if s.isTls {
                    pumpTlsWrite(s)
                }
                flushRawOut(s)
            }
            tearDown(s, reason: reason, error: TerraScaleError(kind: .aborted, code: "socket_closed", message: "The channel socket is closed."))
        }
        _ = scratch
    }

    private func handleEvents(_ s: IoSession, revents: Int16, scratch: inout [UInt8]) {
        if s.phase == .connecting {
            var err: Int32 = 0
            var len = socklen_t(MemoryLayout<Int32>.size)
            _ = getsockopt(s.fd, SOL_SOCKET, SO_ERROR, &err, &len)
            if err != 0 {
                tearDown(s, reason: "", error: TerraScaleError(kind: .network, code: "socket_closed", message: "Could not connect to \(s.host) (errno \(err))."))
                return
            }
            if s.isTls {
                guard let tls = OpenSslTlsLibrary.shared,
                      let pair = tls.createSession(host: s.host) else {
                    tearDown(s, reason: "", error: TerraScaleError(kind: .invalid, code: "socket_unavailable", message: "Could not initialize TLS session for \(s.host)."))
                    return
                }
                s.ssl = pair.ssl
                s.rbio = pair.rbio
                s.wbio = pair.wbio
                s.phase = .tlsHandshake
                advanceTlsHandshake(s)
            } else {
                s.phase = .httpUpgrade
                s.appendRawOut(s.requestBytes)
                flushRawOut(s)
            }
            return
        }

        if (revents & Int16(POLLOUT)) != 0 {
            if s.isTls && s.phase == .open {
                pumpTlsWrite(s)
            }
            flushRawOut(s)
        }

        if (revents & Int16(POLLIN | POLLERR | POLLHUP)) != 0 && s.phase != .closed {
            var gotEof = false
            while true {
                let n = Glibc.recv(s.fd, &scratch, scratch.count, 0)
                if n > 0 {
                    if s.isTls {
                        guard let tls = OpenSslTlsLibrary.shared, let rbio = s.rbio else {
                            tearDown(s, reason: "", error: TerraScaleError(kind: .network, code: "socket_closed", message: "TLS session unavailable."))
                            return
                        }
                        _ = scratch.withUnsafeBytes { raw in
                            tls.bioWrite(rbio, raw.baseAddress, Int32(n))
                        }
                    } else {
                        if s.rawIn.count - s.rawInOffset + n > 1024 * 1024 {
                            tearDown(s, reason: "frame_too_large", error: TerraScaleError(kind: .network, code: "frame_too_large", message: "Inbound buffer exceeded limit."))
                            return
                        }
                        s.rawIn.append(contentsOf: scratch.prefix(n))
                    }
                } else if n == 0 {
                    gotEof = true
                    break
                } else {
                    if errno == EAGAIN || errno == EWOULDBLOCK {
                        break
                    }
                    if errno == EINTR {
                        continue
                    }
                    gotEof = true
                    break
                }
            }
            if s.isTls {
                if s.phase == .tlsHandshake {
                    advanceTlsHandshake(s)
                }
                if s.phase == .httpUpgrade || s.phase == .open {
                    pumpTlsRead(s, scratch: &scratch)
                    pumpTlsWrite(s)
                    flushRawOut(s)
                }
            }
            if s.phase == .httpUpgrade {
                parseUpgradeResponse(s)
            }
            if s.phase == .open {
                parseFrames(s)
                if s.isTls {
                    pumpTlsWrite(s)
                }
                flushRawOut(s)
            }
            if gotEof && s.phase != .closed {
                tearDown(s, reason: s.closeReason, error: TerraScaleError(kind: .network, code: "socket_closed", message: "Connection closed."))
            }
        }
    }

    private func advanceTlsHandshake(_ s: IoSession) {
        guard let tls = OpenSslTlsLibrary.shared, let ssl = s.ssl else { return }
        let rc = tls.sslConnect(ssl)
        drainWbio(s)
        flushRawOut(s)
        if rc == 1 {
            let verify = tls.sslGetVerifyResult(ssl)
            guard verify == 0 else {
                tearDown(s, reason: "", error: TerraScaleError(kind: .network, code: "tls_verify_failed", message: "TLS certificate verification failed (code \(verify))."))
                return
            }
            s.phase = .httpUpgrade
            s.queuePlainOut(s.requestBytes)
            pumpTlsWrite(s)
            flushRawOut(s)
            return
        }
        let err = tls.sslGetError(ssl, rc)
        if err != 2 && err != 3 {
            tearDown(s, reason: "", error: TerraScaleError(kind: .network, code: "tls_handshake_failed", message: "TLS handshake failed (OpenSSL error \(err))."))
        }
    }

    private func pumpTlsRead(_ s: IoSession, scratch: inout [UInt8]) {
        guard let tls = OpenSslTlsLibrary.shared, let ssl = s.ssl else { return }
        while s.phase == .httpUpgrade || s.phase == .open {
            let n = scratch.withUnsafeMutableBytes { raw in
                tls.sslRead(ssl, raw.baseAddress, Int32(raw.count))
            }
            drainWbio(s)
            if n > 0 {
                if s.rawIn.count - s.rawInOffset + Int(n) > 1024 * 1024 {
                    tearDown(s, reason: "frame_too_large", error: TerraScaleError(kind: .network, code: "frame_too_large", message: "Inbound buffer exceeded limit."))
                    return
                }
                s.rawIn.append(contentsOf: scratch.prefix(Int(n)))
                continue
            }
            let err = tls.sslGetError(ssl, n)
            if err == 2 || err == 3 {
                break
            }
            if err == 6 {
                tearDown(s, reason: s.closeReason, error: TerraScaleError(kind: .network, code: "socket_closed", message: "TLS connection closed."))
                return
            }
            tearDown(s, reason: s.closeReason, error: TerraScaleError(kind: .network, code: "socket_closed", message: "TLS read failed (OpenSSL error \(err))."))
            return
        }
    }

    private func pumpTlsWrite(_ s: IoSession) {
        guard let tls = OpenSslTlsLibrary.shared, let ssl = s.ssl else { return }
        while s.plainOutOffset < s.plainOut.count {
            let remaining = s.plainOut.count - s.plainOutOffset
            let n = s.plainOut.withUnsafeBytes { raw -> Int32 in
                guard let base = raw.baseAddress else { return 0 }
                return tls.sslWrite(ssl, base.advanced(by: s.plainOutOffset), Int32(remaining))
            }
            drainWbio(s)
            if n > 0 {
                s.plainOutOffset += Int(n)
                continue
            }
            let err = tls.sslGetError(ssl, n)
            if err == 2 || err == 3 {
                break
            }
            tearDown(s, reason: s.closeReason, error: TerraScaleError(kind: .network, code: "socket_closed", message: "TLS write failed (OpenSSL error \(err))."))
            return
        }
        if s.plainOutOffset == s.plainOut.count {
            s.plainOut.removeAll(keepingCapacity: true)
            s.plainOutOffset = 0
        }
    }

    private func drainWbio(_ s: IoSession) {
        guard let tls = OpenSslTlsLibrary.shared, let wbio = s.wbio else { return }
        var buf = [UInt8](repeating: 0, count: 16384)
        while tls.bioCtrlPending(wbio) > 0 {
            let n = buf.withUnsafeMutableBytes { raw in
                tls.bioRead(wbio, raw.baseAddress, Int32(raw.count))
            }
            if n <= 0 { break }
            s.appendRawOut(Array(buf.prefix(Int(n))))
        }
    }

    private func flushRawOut(_ s: IoSession) {
        while s.rawOutOffset < s.rawOut.count {
            let remaining = s.rawOut.count - s.rawOutOffset
            let n = s.rawOut.withUnsafeBytes { raw -> Int in
                guard let base = raw.baseAddress else { return 0 }
                return Glibc.send(s.fd, base.advanced(by: s.rawOutOffset), remaining, Int32(MSG_NOSIGNAL))
            }
            if n > 0 {
                s.rawOutOffset += n
                continue
            }
            if n < 0 && (errno == EAGAIN || errno == EWOULDBLOCK) {
                break
            }
            if n < 0 && errno == EINTR {
                continue
            }
            tearDown(s, reason: s.closeReason, error: TerraScaleError(kind: .network, code: "socket_closed", message: "Socket send failed."))
            return
        }
        if s.rawOutOffset == s.rawOut.count {
            s.rawOut.removeAll(keepingCapacity: true)
            s.rawOutOffset = 0
        }
    }

    private func parseUpgradeResponse(_ s: IoSession) {
        let count = s.rawIn.count - s.rawInOffset
        var endIdx: Int?
        if count >= 4 {
            for i in s.rawInOffset...(s.rawIn.count - 4) {
                if s.rawIn[i] == 13 && s.rawIn[i + 1] == 10 && s.rawIn[i + 2] == 13 && s.rawIn[i + 3] == 10 {
                    endIdx = i
                    break
                }
            }
        }
        guard let sep = endIdx else {
            if count > 32768 {
                tearDown(s, reason: "protocol_error", error: TerraScaleError(kind: .network, code: "protocol_error", message: "WebSocket handshake header too large."))
            }
            return
        }
        let head = String(decoding: s.rawIn[s.rawInOffset..<sep], as: UTF8.self)
        s.rawInOffset = sep + 4
        s.compactIn()
        let lines = head.split(separator: "\r\n", omittingEmptySubsequences: false)
        let firstLine = lines.first.map(String.init) ?? ""
        let parts = firstLine.split(separator: " ")
        let status = parts.count >= 2 ? Int(parts[1]) ?? 0 : 0
        guard status == 101 else {
            let code = status == 401 ? "unauthorized" : (status == 403 ? "forbidden" : "websocket_upgrade_failed")
            tearDown(s, reason: "", error: TerraScaleError(kind: .http, code: code, message: "WebSocket upgrade failed with HTTP \(status).", status: status > 0 ? status : nil))
            return
        }
        var accept = ""
        for line in lines.dropFirst() {
            if let colon = line.firstIndex(of: ":") {
                let name = line[..<colon].trimmingCharacters(in: .whitespaces).lowercased()
                if name == "sec-websocket-accept" {
                    accept = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
                    break
                }
            }
        }
        guard accept == s.expectedAccept else {
            tearDown(s, reason: "protocol_error", error: TerraScaleError(kind: .network, code: "protocol_error", message: "Invalid Sec-WebSocket-Accept header."))
            return
        }
        s.phase = .open
        s.succeedOpen()
    }

    private func parseFrames(_ s: IoSession) {
        while s.phase == .open {
            let avail = s.rawIn.count - s.rawInOffset
            if avail < 2 { break }
            let b0 = s.rawIn[s.rawInOffset]
            let b1 = s.rawIn[s.rawInOffset + 1]
            let fin = (b0 & 0x80) != 0
            let opcode = b0 & 0x0F
            let masked = (b1 & 0x80) != 0
            var length = UInt64(b1 & 0x7F)
            var headerLen = 2
            if length == 126 {
                if avail < 4 { break }
                length = (UInt64(s.rawIn[s.rawInOffset + 2]) << 8) | UInt64(s.rawIn[s.rawInOffset + 3])
                headerLen = 4
            } else if length == 127 {
                if avail < 10 { break }
                length = 0
                for i in 0..<8 {
                    length = (length << 8) | UInt64(s.rawIn[s.rawInOffset + 2 + i])
                }
                headerLen = 10
            }
            if length > 1024 * 1024 {
                tearDown(s, reason: "frame_too_large", error: TerraScaleError(kind: .network, code: "frame_too_large", message: "Inbound frame exceeded limit."))
                return
            }
            let maskLen = masked ? 4 : 0
            let totalLen = headerLen + maskLen + Int(length)
            if avail < totalLen { break }
            let payloadStart = s.rawInOffset + headerLen + maskLen
            var payload = Array(s.rawIn[payloadStart..<(payloadStart + Int(length))])
            if masked {
                let mStart = s.rawInOffset + headerLen
                for i in 0..<payload.count {
                    payload[i] ^= s.rawIn[mStart + (i & 3)]
                }
            }
            s.rawInOffset += totalLen
            s.compactIn()
            if opcode == 0x8 {
                let reason = payload.count > 2 ? String(decoding: payload[2..<payload.count], as: UTF8.self) : ""
                s.closeReason = reason
                tearDown(s, reason: reason, error: TerraScaleError(kind: .network, code: "socket_closed", message: "Server closed WebSocket."))
                return
            }
            if opcode == 0x9 {
                let pong = ChannelPlatformSocket.encodeFrame(opcode: 0xA, payload: Array(payload.prefix(125)))
                s.queuePlainOut(pong)
                continue
            }
            if opcode == 0xA {
                continue
            }
            if opcode == 0x1 {
                if fin {
                    s.deliver((String(decoding: payload, as: UTF8.self), nil))
                } else {
                    s.frag = payload
                    s.inFrag = true
                }
            } else if opcode == 0x0 && s.inFrag {
                s.frag.append(contentsOf: payload)
                if s.frag.count > 1024 * 1024 {
                    tearDown(s, reason: "frame_too_large", error: TerraScaleError(kind: .network, code: "frame_too_large", message: "Fragmented frame exceeded limit."))
                    return
                }
                if fin {
                    s.inFrag = false
                    let text = String(decoding: s.frag, as: UTF8.self)
                    s.frag.removeAll(keepingCapacity: true)
                    s.deliver((text, nil))
                }
            }
        }
    }

    private func tearDown(_ s: IoSession, reason: String, error: Error) {
        if s.phase == .closed { return }
        s.phase = .closed
        s.closeReason = reason
        sessions.removeValue(forKey: s.id)
        byFd.removeValue(forKey: s.fd)
        if let ssl = s.ssl, let tls = OpenSslTlsLibrary.shared {
            _ = tls.sslShutdown(ssl)
            tls.sslFree(ssl)
            s.ssl = nil
            s.rbio = nil
            s.wbio = nil
        }
        _ = Glibc.shutdown(s.fd, Int32(SHUT_RDWR))
        _ = Glibc.close(s.fd)
        s.failOpen(error)
        let waiters = s.receiveWaiters
        s.receiveWaiters.removeAll()
        for w in waiters {
            w.resume(returning: (nil, reason))
        }
    }
}
#endif
