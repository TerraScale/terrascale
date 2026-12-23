import Foundation

public let terraScaleReadTokenHeader = "x-terrascale-read-token"

private let edgeReadTokenRefreshMarginSeconds: TimeInterval = 30

struct CachedReadToken: Sendable {
    let projectId: String
    let token: String
    let expiresAt: Int64
}

private struct EdgeReadTokenPayload: Decodable {
    let p: String
    let s: String
    let exp: Int64
}

func parseEdgeReadToken(_ raw: String?) -> CachedReadToken? {
    guard let raw, !raw.isEmpty, !raw.contains("\r"), !raw.contains("\n"), isValidHeaderValue(raw) else {
        return nil
    }
    let parts = raw.split(separator: ".", omittingEmptySubsequences: false)
    guard parts.count == 3, parts[0] == "v0", !parts[1].isEmpty, !parts[2].isEmpty else {
        return nil
    }
    var base64 = String(parts[1])
        .replacingOccurrences(of: "-", with: "+")
        .replacingOccurrences(of: "_", with: "/")
    let remainder = base64.count % 4
    if remainder != 0 {
        base64.append(String(repeating: "=", count: 4 - remainder))
    }
    guard let decoded = Data(base64Encoded: base64),
          let payload = try? JSONDecoder().decode(EdgeReadTokenPayload.self, from: decoded),
          !payload.p.isEmpty,
          payload.s == "read",
          payload.exp > 0 else {
        return nil
    }
    return CachedReadToken(projectId: payload.p, token: raw, expiresAt: payload.exp)
}

final class ReadTokenCache: @unchecked Sendable {
    private let lock = NSLock()
    private var entries: [String: CachedReadToken] = [:]
    private var owner: String?

    func get(projectKey: String, bearer: String?, now: TimeInterval = Date().timeIntervalSince1970) -> CachedReadToken? {
        lock.lock()
        defer { lock.unlock() }
        guard owner == bearer, let entry = entries[projectKey] else {
            return nil
        }
        if Double(entry.expiresAt) > now + edgeReadTokenRefreshMarginSeconds {
            return entry
        }
        entries.removeValue(forKey: projectKey)
        return nil
    }

    func observe(_ raw: String?, bearer: String?, inferredProject: Bool, now: TimeInterval = Date().timeIntervalSince1970) {
        guard let entry = parseEdgeReadToken(raw),
              Double(entry.expiresAt) > now + edgeReadTokenRefreshMarginSeconds else {
            return
        }
        lock.lock()
        defer { lock.unlock() }
        if owner != bearer {
            entries.removeAll()
            owner = bearer
        }
        putLocked(key: entry.projectId, entry: entry)
        if inferredProject {
            putLocked(key: "", entry: entry)
        }
    }

    func evict(projectKey: String, token: String) {
        lock.lock()
        defer { lock.unlock() }
        if let current = entries[projectKey], current.token == token {
            entries.removeValue(forKey: projectKey)
        }
        if projectKey.isEmpty {
            let staleKeys = entries.compactMap { $0.value.token == token ? $0.key : nil }
            for key in staleKeys {
                entries.removeValue(forKey: key)
            }
            return
        }
        if let inferred = entries[""], inferred.token == token {
            entries.removeValue(forKey: "")
        }
    }

    func clear() {
        lock.lock()
        defer { lock.unlock() }
        entries.removeAll()
    }

    private func putLocked(key: String, entry: CachedReadToken) {
        if let existing = entries[key], entry.expiresAt < existing.expiresAt {
            return
        }
        entries[key] = entry
    }
}

func eligibleReadProjectKey(method: String, path: String) -> String? {
    guard method == "GET" else {
        return nil
    }
    let route = path.split(separator: "?", maxSplits: 1, omittingEmptySubsequences: false).first.map(String.init) ?? path
    guard route.hasPrefix("/"), !route.hasSuffix("/"), !route.contains("//") else {
        return nil
    }
    let parts = route.split(separator: "/", omittingEmptySubsequences: true)
    if parts.first == "projects" {
        guard parts.count == 7 || parts.count == 8,
              parts[2] == "databases",
              parts[4] == "collections" else {
            return nil
        }
        if parts.count == 7 {
            guard parts[6] == "documents" || parts[6] == "count" || parts[6] == "search" else {
                return nil
            }
        } else if parts[6] != "documents" {
            return nil
        }
        let segment = String(parts[1])
        return segment.removingPercentEncoding ?? segment
    }
    if parts.first == "databases" {
        guard parts.count == 5 || parts.count == 6,
              parts[2] == "collections" else {
            return nil
        }
        if parts.count == 5 {
            guard parts[4] == "documents" || parts[4] == "count" || parts[4] == "search" else {
                return nil
            }
        } else if parts[4] != "documents" {
            return nil
        }
        return ""
    }
    return nil
}

func isInferredProjectPath(_ path: String) -> Bool {
    path.hasPrefix("/databases/")
}
