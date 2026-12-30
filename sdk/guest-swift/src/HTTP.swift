import FoundationEssentials

typealias Request = Packet<HandleInput>
typealias Response = Packet<HandleOutput>
typealias Cookie = HandleOutputCookiesItem
typealias Handler = (Request) throws -> Response

func serve(_ handler: Handler) -> Int32 {
    invoke { (request: Request) -> Response in
        do { return try handler(request) }
        catch GuestError.unauthorized { return .text("unauthorized", status: 401) }
        catch GuestError.invalidParameter { return .text("bad request", status: 400) }
    }
}

extension Request {
    func requireUser() throws -> AuthSessionResultUser {
        guard let user = meta.user else { throw GuestError.unauthorized }
        return user
    }

    func json<T: Decodable>(_ type: T.Type) throws -> T {
        do { return try JSONDecoder().decode(type, from: body) }
        catch { throw GuestError.invalidParameter }
    }

    var signIn: String { meta.mount + "/_auth/login" }
    var signOut: String { meta.mount + "/_auth/logout" }

    func asset(_ path: String) -> String { meta.mount + "/assets/" + path }

    func sharedAsset(_ key: String) -> String? {
        guard case .string(let url) = meta.sharedAssets?[key] else { return nil }
        return url
    }

    var form: [String: String] {
        var fields = meta.fields.compactMapValues { value -> String? in
            if case .string(let s) = value { return s }
            return nil
        }
        guard meta.headers.contains(where: { $0.first?.lowercased() == "content-type" && $0.last?.lowercased().hasPrefix("application/x-www-form-urlencoded") == true }) else { return fields }
        for item in String(decoding: body, as: UTF8.self).split(separator: "&") {
            let parts = item.split(separator: "=", maxSplits: 1, omittingEmptySubsequences: false)
            func decode(_ s: Substring) -> String? {
                String(s.map { $0 == "+" ? " " : $0 }).percentDecoded
            }
            if let key = decode(parts[0]), let value = decode(parts.count == 2 ? parts[1] : "") { fields[key] = value }
        }
        return fields
    }
}

extension Response {
    static func text(_ value: String, status: Int64 = 200, type: String = "text/plain; charset=utf-8") -> Self {
        Packet(meta: .init(status: status, headers: [["content-type", type]]), body: Data(value.utf8))
    }

    static func html(_ html: String) -> Self { .text(html, type: "text/html; charset=utf-8") }

    static func json<T: Encodable>(_ value: T, status: Int64 = 200) throws -> Self {
        Packet(meta: .init(status: status, headers: [["content-type", "application/json"]]), body: try JSONEncoder().encode(value))
    }

    func cached(seconds: Int, tags: [String] = []) -> Self {
        var copy = self
        copy.meta.headers = (meta.headers ?? []) + [["Cache-Control", "public, s-maxage=\(seconds)"], ["X-TS-Cache-Tags", tags.joined(separator: ",")]]
        return copy
    }
}

func autoUpdateScript(_ request: Request, idle: UInt? = nil, every: UInt? = nil, nonce: String? = nil) -> String {
    var mount = request.meta.mount
    while mount.last == "/" { mount.removeLast() }
    var tag = "<script defer src=\"\(escapeHTML(mount))/_ts/u.js\""
    if let idle { tag += " data-idle=\"\(idle)\"" }
    if let every { tag += " data-every=\"\(every)\"" }
    if let nonce { tag += " nonce=\"\(escapeHTML(nonce))\"" }
    return tag + "></script>"
}

func escapeHTML(_ text: String) -> String {
    var result = ""
    for c in text.unicodeScalars {
        switch c {
        case "&": result += "&amp;"
        case "<": result += "&lt;"
        case ">": result += "&gt;"
        case "\"": result += "&quot;"
        case "'": result += "&#39;"
        default: result.unicodeScalars.append(c)
        }
    }
    return result
}

struct Parameters {
    let values: [String: String]
    func get<T: LosslessStringConvertible>(_ key: String, as: T.Type = String.self) throws -> T {
        guard let raw = values[key], let value = T(raw) else { throw GuestError.invalidParameter }
        return value
    }
}

struct Router {
    private var routes: [(String, String, (Request, Parameters) throws -> Response)] = []

    mutating func route(_ method: String, _ path: String, _ handler: @escaping (Request, Parameters) throws -> Response) {
        routes.append((method, path, handler))
    }

    func callAsFunction(_ request: Request) throws -> Response {
        let parts = request.meta.path.split(separator: "/", omittingEmptySubsequences: false)
        next: for (method, path, handler) in routes where method == request.meta.method {
            let pattern = path.split(separator: "/", omittingEmptySubsequences: false)
            guard parts.count == pattern.count else { continue }
            var params: [String: String] = [:]
            for (key, part) in zip(pattern, parts) {
                if key.first == ":" {
                    guard !part.isEmpty, let value = String(part).percentDecoded else { continue next }
                    params[String(key.dropFirst())] = value
                } else if key != part { continue next }
            }
            return try handler(request, Parameters(values: params))
        }
        return .text("not found", status: 404)
    }
}

private extension String {
    var percentDecoded: String? {
        var bytes: [UInt8] = []
        var iterator = utf8.makeIterator()
        while let b = iterator.next() {
            if b != 37 {
                bytes.append(b)
            } else {
                guard let a = iterator.next(), let c = iterator.next(),
                      let hi = Character(UnicodeScalar(a)).hexDigitValue,
                      let lo = Character(UnicodeScalar(c)).hexDigitValue else { return nil }
                bytes.append(UInt8(hi * 16 + lo))
            }
        }
        return String(validating: bytes, as: UTF8.self)
    }
}

extension Request {
    func cookie(_ name: String) -> String? {
        guard case .string(let value) = meta.cookies[name] else { return nil }
        return value
    }

    func sharedAsset(_ bundle: String, file: String) -> String? {
        guard let base = sharedAsset(bundle) else { return nil }
        return base + (base.hasSuffix("/") ? "" : "/") + file.drop(while: { $0 == "/" })
    }

    func signIn(page: String) -> String { signIn + "?page=" + queryComponent(page) }
    func signOut(page: String) -> String { signOut + "?page=" + queryComponent(page) }

    private func queryComponent(_ value: String) -> String {
        value.utf8.map { byte in
            switch byte {
            case 65...90, 97...122, 48...57, 45, 46, 95, 126: return String(UnicodeScalar(byte))
            default: return (byte < 16 ? "%0" : "%") + String(byte, radix: 16, uppercase: true)
            }
        }.joined()
    }
}
