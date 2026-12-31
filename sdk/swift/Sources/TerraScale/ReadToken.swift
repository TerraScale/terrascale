import Foundation

public let terraScaleReadTokenHeader = "x-terrascale-read-token"

private let edgeReadTokenRefreshMarginSeconds: TimeInterval = 30
private let projectsTokenBytes: [UInt8] = Array("projects".utf8)
private let databasesTokenBytes: [UInt8] = Array("databases".utf8)
private let collectionsTokenBytes: [UInt8] = Array("collections".utf8)
private let documentsTokenBytes: [UInt8] = Array("documents".utf8)
private let countTokenBytes: [UInt8] = Array("count".utf8)
private let searchTokenBytes: [UInt8] = Array("search".utf8)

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
    guard let raw, !raw.isEmpty, isValidHeaderValue(raw) else {
        return nil
    }
    let bytes = raw.utf8
    var firstDot: String.UTF8View.Index?
    var secondDot: String.UTF8View.Index?
    var dotCount = 0
    var idx = bytes.startIndex
    while idx < bytes.endIndex {
        let byte = bytes[idx]
        if byte == 0x2E {
            dotCount += 1
            if dotCount == 1 {
                firstDot = idx
            } else if dotCount == 2 {
                secondDot = idx
            } else {
                return nil
            }
        }
        idx = bytes.index(after: idx)
    }
    guard dotCount == 2, let dot1 = firstDot, let dot2 = secondDot else {
        return nil
    }
    let payloadStart = bytes.index(after: dot1)
    let sigStart = bytes.index(after: dot2)
    guard payloadStart < dot2, sigStart < bytes.endIndex else {
        return nil
    }
    guard bytes.startIndex < dot1 else {
        return nil
    }
    let i1 = bytes.index(after: bytes.startIndex)
    guard i1 < dot1, bytes[bytes.startIndex] == 0x76, bytes[i1] == 0x30, bytes.index(after: i1) == dot1 else {
        return nil
    }
    let payloadCount = bytes.distance(from: payloadStart, to: dot2)
    let remainder = payloadCount % 4
    let padCount = remainder == 0 ? 0 : (4 - remainder)
    var b64Bytes: [UInt8] = []
    b64Bytes.reserveCapacity(payloadCount + padCount)
    var cursor = payloadStart
    while cursor < dot2 {
        let byte = bytes[cursor]
        if byte == 0x2D {
            b64Bytes.append(0x2B)
        } else if byte == 0x5F {
            b64Bytes.append(0x2F)
        } else {
            b64Bytes.append(byte)
        }
        cursor = bytes.index(after: cursor)
    }
    if padCount > 0 {
        for _ in 0..<padCount {
            b64Bytes.append(0x3D)
        }
    }
    guard let decoded = Data(base64Encoded: Data(b64Bytes)),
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
        guard owner == bearer, !entries.isEmpty, let entry = entries[projectKey] else {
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
        if !entries.isEmpty {
            entries.removeAll()
        }
    }

    private func putLocked(key: String, entry: CachedReadToken) {
        if let existing = entries[key], entry.expiresAt < existing.expiresAt {
            return
        }
        entries[key] = entry
    }
}

private func segMatches(
    _ utf8: String.UTF8View,
    start: String.UTF8View.Index,
    end: String.UTF8View.Index,
    expected: [UInt8]
) -> Bool {
    var idx = start
    var pos = 0
    while idx < end && pos < expected.count {
        if utf8[idx] != expected[pos] {
            return false
        }
        idx = utf8.index(after: idx)
        pos += 1
    }
    return idx == end && pos == expected.count
}

func eligibleReadProjectKey(method: String, path: String) -> String? {
    guard method == "GET" else {
        return nil
    }
    let utf8 = path.utf8
    guard let first = utf8.first, first == 0x2F else {
        return nil
    }
    var routeEnd = utf8.startIndex
    while routeEnd < utf8.endIndex && utf8[routeEnd] != 0x3F {
        routeEnd = utf8.index(after: routeEnd)
    }
    if routeEnd > utf8.startIndex && utf8[utf8.index(before: routeEnd)] == 0x2F {
        return nil
    }
    var starts: [String.UTF8View.Index] = []
    var ends: [String.UTF8View.Index] = []
    starts.reserveCapacity(8)
    ends.reserveCapacity(8)
    var idx = utf8.index(after: utf8.startIndex)
    while idx < routeEnd {
        let start = idx
        while idx < routeEnd && utf8[idx] != 0x2F {
            idx = utf8.index(after: idx)
        }
        if start == idx {
            return nil
        }
        if starts.count >= 8 {
            return nil
        }
        starts.append(start)
        ends.append(idx)
        if idx < routeEnd {
            idx = utf8.index(after: idx)
        }
    }
    let count = starts.count
    guard count >= 5 else {
        return nil
    }
    if segMatches(utf8, start: starts[0], end: ends[0], expected: projectsTokenBytes) {
        guard count == 7 || count == 8,
              !utf8[starts[3]..<ends[3]].starts(with: "tsdb_".utf8),
              segMatches(utf8, start: starts[2], end: ends[2], expected: databasesTokenBytes),
              segMatches(utf8, start: starts[4], end: ends[4], expected: collectionsTokenBytes) else {
            return nil
        }
        if count == 7 {
            guard segMatches(utf8, start: starts[6], end: ends[6], expected: documentsTokenBytes)
                || segMatches(utf8, start: starts[6], end: ends[6], expected: countTokenBytes)
                || segMatches(utf8, start: starts[6], end: ends[6], expected: searchTokenBytes) else {
                return nil
            }
        } else if !segMatches(utf8, start: starts[6], end: ends[6], expected: documentsTokenBytes) {
            return nil
        }
        let segment = String(decoding: utf8[starts[1]..<ends[1]], as: UTF8.self)
        return segment.removingPercentEncoding ?? segment
    }
    if segMatches(utf8, start: starts[0], end: ends[0], expected: databasesTokenBytes) {
        guard count == 5 || count == 6,
              !utf8[starts[1]..<ends[1]].starts(with: "tsdb_".utf8),
              segMatches(utf8, start: starts[2], end: ends[2], expected: collectionsTokenBytes) else {
            return nil
        }
        if count == 5 {
            guard segMatches(utf8, start: starts[4], end: ends[4], expected: documentsTokenBytes)
                || segMatches(utf8, start: starts[4], end: ends[4], expected: countTokenBytes)
                || segMatches(utf8, start: starts[4], end: ends[4], expected: searchTokenBytes) else {
                return nil
            }
        } else if !segMatches(utf8, start: starts[4], end: ends[4], expected: documentsTokenBytes) {
            return nil
        }
        return ""
    }
    return nil
}

func isInferredProjectPath(_ path: String) -> Bool {
    path.hasPrefix("/databases/")
}
