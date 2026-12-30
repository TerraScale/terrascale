import Foundation
#if canImport(Glibc)
import Glibc
#endif

#if !canImport(Darwin)
enum IoCommand {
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

final class IoSession {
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
    var readEnded = false
    var deadline = ChannelIoReactor.now() + 15

    var queuedOut: Int { rawOut.count - rawOutOffset + plainOut.count - plainOutOffset }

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

final class ChannelIoReactor: @unchecked Sendable {
    static let shared = ChannelIoReactor()

    private let lock = NSLock()
    private var nextSocketId: UInt64 = 1
    private var commands: [IoCommand] = []
    private let wakeReadFd: Int32
    private let wakeWriteFd: Int32
    private var sessions: [UInt64: IoSession] = [:]
    private var byFd: [Int32: IoSession] = [:]
    private var ended: [UInt64: IoSession] = [:]

    static let maxQueuedBytes = 4 * 1024 * 1024
    static let silenceSeconds: TimeInterval = 90

    static func now() -> TimeInterval {
        ProcessInfo.processInfo.systemUptime
    }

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
            let ready = poll(&pollFds, nfds_t(pollFds.count), sessions.isEmpty ? -1 : 1_000)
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
            let time = Self.now()
            for s in Array(sessions.values) where s.deadline <= time {
                tearDown(s, reason: "", error: TerraScaleError(kind: .network, code: "timeout", message: "The channel server did not answer in time."))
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
            guard s.queuedOut + frame.count <= Self.maxQueuedBytes else {
                cont.resume(throwing: TerraScaleError(kind: .network, code: "send_queue_full", message: "The connection is too slow for the messages that wait to be sent."))
                return
            }
            s.queuePlainOut(frame)
            if s.isTls {
                pumpTlsWrite(s)
            }
            flushRawOut(s)
            cont.resume()
        case let .receive(id, cont):
            guard let s = sessions[id] ?? ended[id] else {
                cont.resume(returning: (nil, ""))
                return
            }
            if !s.receiveQueue.isEmpty {
                cont.resume(returning: s.receiveQueue.removeFirst())
            } else if s.phase == .closed {
                ended.removeValue(forKey: id)
                cont.resume(returning: (nil, s.closeReason))
            } else {
                s.receiveWaiters.append(cont)
            }
        case let .close(id, closeFrame, reason):
            ended.removeValue(forKey: id)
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
            ended.removeValue(forKey: id)
        }
        _ = scratch
    }

    private func handleEvents(_ s: IoSession, revents: Int16, scratch: inout [UInt8]) {
        if s.phase == .connecting {
            guard (revents & Int16(POLLOUT | POLLERR | POLLHUP)) != 0 else { return }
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
                    if s.phase == .open { s.deadline = Self.now() + Self.silenceSeconds }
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
            if s.isTls && s.phase == .httpUpgrade {
                pumpTlsWrite(s)
                flushRawOut(s)
            }
            if (gotEof || s.readEnded) && s.phase != .closed {
                tearDown(s, reason: s.closeReason, error: TerraScaleError(kind: .network, code: "socket_closed", message: "Connection closed."))
            }
        }
    }

    private func advanceTlsHandshake(_ s: IoSession) {
        guard let tls = OpenSslTlsLibrary.shared, let ssl = s.ssl else { return }
        tls.errClearError()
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
            tls.errClearError()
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
            s.readEnded = true
            return
        }
    }

    private func pumpTlsWrite(_ s: IoSession) {
        guard let tls = OpenSslTlsLibrary.shared, let ssl = s.ssl else { return }
        while s.plainOutOffset < s.plainOut.count {
            let remaining = s.plainOut.count - s.plainOutOffset
            tls.errClearError()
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
            stopWriting(s)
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
            stopWriting(s)
            return
        }
        if s.rawOutOffset == s.rawOut.count {
            s.rawOut.removeAll(keepingCapacity: true)
            s.rawOutOffset = 0
        }
    }

    private func stopWriting(_ s: IoSession) {
        s.plainOut.removeAll()
        s.plainOutOffset = 0
        s.rawOut.removeAll()
        s.rawOutOffset = 0
        s.deadline = min(s.deadline, Self.now() + 1)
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
        s.deadline = Self.now() + Self.silenceSeconds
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
        let wasOpen = s.openCont == nil
        s.phase = .closed
        s.closeReason = reason
        sessions.removeValue(forKey: s.id)
        byFd.removeValue(forKey: s.fd)
        if let ssl = s.ssl, let tls = OpenSslTlsLibrary.shared {
            tls.errClearError()
            _ = tls.sslShutdown(ssl)
            tls.sslFree(ssl)
            s.ssl = nil
            s.rbio = nil
            s.wbio = nil
        }
        _ = Glibc.shutdown(s.fd, Int32(SHUT_RDWR))
        _ = Glibc.close(s.fd)
        s.failOpen(error)
        if wasOpen && s.receiveWaiters.isEmpty { ended[s.id] = s }
        let waiters = s.receiveWaiters
        s.receiveWaiters.removeAll()
        for w in waiters {
            w.resume(returning: (nil, reason))
        }
    }
}
#endif
