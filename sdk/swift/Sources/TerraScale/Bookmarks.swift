import Foundation

private let projectsBytes: [UInt8] = Array("projects".utf8)
private let databasesBytes: [UInt8] = Array("databases".utf8)

private func sliceEqualsBytes(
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

func bookmarkScope(_ path: String) -> String {
    let utf8 = path.utf8
    var routeEnd = utf8.startIndex
    while routeEnd < utf8.endIndex && utf8[routeEnd] != 0x3F {
        routeEnd = utf8.index(after: routeEnd)
    }
    var seg0Start = utf8.startIndex
    var seg0End = utf8.startIndex
    var seg1Start = utf8.startIndex
    var seg1End = utf8.startIndex
    var seg2Start = utf8.startIndex
    var seg2End = utf8.startIndex
    var seg3Start = utf8.startIndex
    var seg3End = utf8.startIndex
    var count = 0
    var idx = utf8.startIndex
    while idx < routeEnd {
        while idx < routeEnd && utf8[idx] == 0x2F {
            idx = utf8.index(after: idx)
        }
        if idx >= routeEnd {
            break
        }
        let start = idx
        while idx < routeEnd && utf8[idx] != 0x2F {
            idx = utf8.index(after: idx)
        }
        switch count {
        case 0:
            seg0Start = start
            seg0End = idx
        case 1:
            seg1Start = start
            seg1End = idx
        case 2:
            seg2Start = start
            seg2End = idx
        case 3:
            seg3Start = start
            seg3End = idx
        default:
            break
        }
        count += 1
        if count >= 4 {
            break
        }
    }
    if count >= 4
        && sliceEqualsBytes(utf8, start: seg0Start, end: seg0End, expected: projectsBytes)
        && sliceEqualsBytes(utf8, start: seg2Start, end: seg2End, expected: databasesBytes) {
        let project = String(decoding: utf8[seg1Start..<seg1End], as: UTF8.self)
        let db = String(decoding: utf8[seg3Start..<seg3End], as: UTF8.self)
        var out = ""
        out.reserveCapacity(project.utf8.count + 1 + db.utf8.count)
        out.append(project)
        out.append("/")
        out.append(db)
        return out
    }
    if count >= 2 && sliceEqualsBytes(utf8, start: seg0Start, end: seg0End, expected: databasesBytes) {
        let db = String(decoding: utf8[seg1Start..<seg1End], as: UTF8.self)
        var out = ""
        out.reserveCapacity(1 + db.utf8.count)
        out.append("/")
        out.append(db)
        return out
    }
    return ""
}

private struct ParsedBookmark: Sendable {
    let seq: UInt64
    let hlc: UInt64
}

private struct BookmarkMark: Sendable {
    let raw: String
    let parsed: ParsedBookmark
}

private func parseBookmarkMark(_ raw: String?) -> BookmarkMark? {
    guard let raw else {
        return nil
    }
    let trimmed = trimWhitespace(raw)
    guard !trimmed.isEmpty, isValidHeaderValue(trimmed) else {
        return nil
    }
    let bytes = trimmed.utf8
    var lastColon: String.UTF8View.Index?
    var secondColon: String.UTF8View.Index?
    var idx = bytes.endIndex
    while idx > bytes.startIndex {
        let prev = bytes.index(before: idx)
        if bytes[prev] == 0x3A {
            if lastColon == nil {
                lastColon = prev
            } else {
                secondColon = prev
                break
            }
        }
        idx = prev
    }
    guard let lc = lastColon, let sc = secondColon, sc > bytes.startIndex else {
        return nil
    }
    let hlcStart = bytes.index(after: lc)
    let seqStart = bytes.index(after: sc)
    guard let hlc = parseUInt64ASCII(bytes, from: hlcStart, to: bytes.endIndex),
          let seq = parseUInt64ASCII(bytes, from: seqStart, to: lc) else {
        return nil
    }
    return BookmarkMark(raw: trimmed, parsed: ParsedBookmark(seq: seq, hlc: hlc))
}

private func isNewerBookmark(_ candidate: ParsedBookmark, than current: ParsedBookmark?) -> Bool {
    guard let current else {
        return true
    }
    return candidate.hlc > current.hlc || (candidate.hlc == current.hlc && candidate.seq > current.seq)
}

private func newerMark(_ left: BookmarkMark?, _ right: BookmarkMark?) -> BookmarkMark? {
    guard let left else {
        return right
    }
    guard let right, isNewerBookmark(right.parsed, than: left.parsed) else {
        return left
    }
    return right
}

struct SessionSnapshot: Sendable {
    let revision: UInt64
    let token: String?
    let bearerHeader: String?
    let tokenValid: Bool
    let bookmark: String?
}

final class SessionBox: @unchecked Sendable {
    private let lock = NSLock()
    private var tokenValue: String?
    private var bearerHeaderValue: String?
    private var tokenValidValue: Bool
    private var marks: [String: BookmarkMark] = [:]
    private var pinned: BookmarkMark?
    private var latest: BookmarkMark?
    private var revisionValue: UInt64 = 1
    private var nextListenerID: UInt64 = 1
    private var listeners: [UInt64: @Sendable () -> Void] = [:]
    let readTokens = ReadTokenCache()

    init(token: String?, bookmark: String?) {
        self.tokenValue = token
        if let token, !token.isEmpty {
            self.bearerHeaderValue = "Bearer \(token)"
            self.tokenValidValue = isValidHeaderValue(token)
        } else {
            self.bearerHeaderValue = nil
            self.tokenValidValue = true
        }
        let mark = parseBookmarkMark(bookmark)
        self.pinned = mark
        self.latest = mark
    }

    var token: String? {
        lock.lock()
        defer { lock.unlock() }
        return tokenValue
    }

    var bookmark: String? {
        lock.lock()
        defer { lock.unlock() }
        return latest?.raw
    }

    var revision: UInt64 {
        lock.lock()
        defer { lock.unlock() }
        return revisionValue
    }

    func snapshot(forScope scope: String, wantBookmark: Bool) -> SessionSnapshot {
        lock.lock()
        let bm: String?
        if wantBookmark && (pinned != nil || !marks.isEmpty) {
            bm = newerMark(marks[scope], pinned)?.raw
        } else {
            bm = nil
        }
        let snap = SessionSnapshot(
            revision: revisionValue,
            token: tokenValue,
            bearerHeader: bearerHeaderValue,
            tokenValid: tokenValidValue,
            bookmark: bm
        )
        lock.unlock()
        return snap
    }

    func bookmark(forScope scope: String) -> String? {
        lock.lock()
        defer { lock.unlock() }
        if pinned == nil && marks.isEmpty {
            return nil
        }
        return newerMark(marks[scope], pinned)?.raw
    }

    func onSessionChange(_ listener: @escaping @Sendable () -> Void) -> @Sendable () -> Void {
        lock.lock()
        let id = nextListenerID
        nextListenerID &+= 1
        listeners[id] = listener
        lock.unlock()
        return { [weak self] in
            guard let self else {
                return
            }
            self.lock.lock()
            self.listeners.removeValue(forKey: id)
            self.lock.unlock()
        }
    }

    func setToken(_ value: String?) {
        readTokens.clear()
        let nextHeader: String?
        let nextValid: Bool
        if let value, !value.isEmpty {
            nextHeader = "Bearer \(value)"
            nextValid = isValidHeaderValue(value)
        } else {
            nextHeader = nil
            nextValid = true
        }
        let callbacks: [@Sendable () -> Void]
        lock.lock()
        if value != tokenValue {
            revisionValue &+= 1
            pinned = nil
            latest = nil
            marks.removeAll()
            tokenValue = value
            bearerHeaderValue = nextHeader
            tokenValidValue = nextValid
            callbacks = Array(listeners.values)
        } else {
            tokenValue = value
            bearerHeaderValue = nextHeader
            tokenValidValue = nextValid
            callbacks = []
        }
        lock.unlock()
        for callback in callbacks {
            callback()
        }
    }

    func setBookmark(_ value: String?) {
        let mark = parseBookmarkMark(value)
        lock.lock()
        pinned = mark
        latest = mark
        if mark == nil {
            marks.removeAll()
        }
        lock.unlock()
    }

    func observeBookmark(_ value: String?, scope: String, expectedRevision: UInt64) {
        guard let value else {
            return
        }
        let trimmed = trimWhitespace(value)
        guard !trimmed.isEmpty else {
            return
        }
        lock.lock()
        defer { lock.unlock() }
        guard revisionValue == expectedRevision else {
            return
        }
        let current = marks[scope]
        if let current, trimmed == current.raw {
            return
        }
        if let mark = parseBookmarkMark(trimmed), isNewerBookmark(mark.parsed, than: current?.parsed) {
            marks[scope] = mark
            latest = newerMark(latest, mark)
        }
    }
}
