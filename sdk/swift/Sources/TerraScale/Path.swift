import Foundation

let hexTable: [UInt8] = Array("0123456789ABCDEF".utf8)

func isASCIIWhitespace(_ byte: UInt8) -> Bool {
    byte == 0x20 || byte == 0x09 || byte == 0x0A || byte == 0x0D || byte == 0x0B || byte == 0x0C
}

func isBlankString(_ value: String) -> Bool {
    let utf8 = value.utf8
    if utf8.isEmpty {
        return true
    }
    for byte in utf8 {
        if byte >= 0x80 {
            return value.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        }
        if !isASCIIWhitespace(byte) {
            return false
        }
    }
    return true
}

func trimWhitespace(_ value: String) -> String {
    let utf8 = value.utf8
    var start = utf8.startIndex
    let end = utf8.endIndex
    while start < end {
        let byte = utf8[start]
        if byte >= 0x80 {
            return value.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        if !isASCIIWhitespace(byte) {
            break
        }
        start = utf8.index(after: start)
    }
    if start == end {
        return ""
    }
    var stop = end
    while stop > start {
        let prev = utf8.index(before: stop)
        let byte = utf8[prev]
        if byte >= 0x80 {
            return value.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        if !isASCIIWhitespace(byte) {
            break
        }
        stop = prev
    }
    if start == utf8.startIndex && stop == end {
        return value
    }
    return String(decoding: utf8[start..<stop], as: UTF8.self)
}

func lowercasedASCII(_ value: String) -> String {
    let utf8 = value.utf8
    var firstUpper: String.UTF8View.Index?
    var idx = utf8.startIndex
    while idx < utf8.endIndex {
        let byte = utf8[idx]
        if byte >= 0x80 {
            return value.lowercased()
        }
        if byte >= 0x41 && byte <= 0x5A {
            firstUpper = idx
            break
        }
        idx = utf8.index(after: idx)
    }
    guard let split = firstUpper else {
        return value
    }
    var out: [UInt8] = []
    out.reserveCapacity(utf8.count)
    out.append(contentsOf: utf8[utf8.startIndex..<split])
    var cur = split
    while cur < utf8.endIndex {
        let byte = utf8[cur]
        if byte >= 0x80 {
            return value.lowercased()
        }
        out.append((byte >= 0x41 && byte <= 0x5A) ? (byte &+ 32) : byte)
        cur = utf8.index(after: cur)
    }
    return String(decoding: out, as: UTF8.self)
}

func equalsIgnoreCaseASCII(_ left: String, _ right: String) -> Bool {
    let l = left.utf8
    let r = right.utf8
    if l.count != r.count {
        return false
    }
    var li = l.startIndex
    var ri = r.startIndex
    while li < l.endIndex {
        var lb = l[li]
        var rb = r[ri]
        if lb >= 0x80 || rb >= 0x80 {
            return left.lowercased() == right.lowercased()
        }
        if lb >= 0x41 && lb <= 0x5A {
            lb &+= 32
        }
        if rb >= 0x41 && rb <= 0x5A {
            rb &+= 32
        }
        if lb != rb {
            return false
        }
        li = l.index(after: li)
        ri = r.index(after: ri)
    }
    return true
}

func parseUInt64ASCII(
    _ bytes: String.UTF8View,
    from start: String.UTF8View.Index,
    to end: String.UTF8View.Index
) -> UInt64? {
    guard start < end else {
        return nil
    }
    var value: UInt64 = 0
    var idx = start
    while idx < end {
        let digit = bytes[idx] &- 48
        guard digit <= 9 else {
            return nil
        }
        let (mul, mulOverflow) = value.multipliedReportingOverflow(by: 10)
        if mulOverflow {
            return nil
        }
        let (sum, addOverflow) = mul.addingReportingOverflow(UInt64(digit))
        if addOverflow {
            return nil
        }
        value = sum
        idx = bytes.index(after: idx)
    }
    return value
}

func appendInt64ASCII(_ value: Int64, to out: inout [UInt8]) {
    if value < 0 {
        out.append(0x2D)
    }
    var magnitude = value.magnitude
    if magnitude < 10 {
        out.append(UInt8(magnitude) &+ 48)
        return
    }
    var digits: (
        UInt8, UInt8, UInt8, UInt8, UInt8,
        UInt8, UInt8, UInt8, UInt8, UInt8,
        UInt8, UInt8, UInt8, UInt8, UInt8,
        UInt8, UInt8, UInt8, UInt8, UInt8
    ) = (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
    var count = 0
    withUnsafeMutableBytes(of: &digits) { buffer in
        while magnitude > 0 {
            let (q, r) = magnitude.quotientAndRemainder(dividingBy: 10)
            buffer[count] = UInt8(r) &+ 48
            count += 1
            magnitude = q
        }
        var i = count - 1
        while i >= 0 {
            out.append(buffer[i])
            i -= 1
        }
    }
}

func isValidHeaderName(_ name: String) -> Bool {
    let utf8 = name.utf8
    guard !utf8.isEmpty else {
        return false
    }
    for byte in utf8 {
        let valid = (byte >= 0x30 && byte <= 0x39)
            || (byte >= 0x41 && byte <= 0x5A)
            || (byte >= 0x61 && byte <= 0x7A)
            || byte == 0x21 || byte == 0x23 || byte == 0x24 || byte == 0x25
            || byte == 0x26 || byte == 0x27 || byte == 0x2A || byte == 0x2B
            || byte == 0x2D || byte == 0x2E || byte == 0x5E || byte == 0x5F
            || byte == 0x60 || byte == 0x7C || byte == 0x7E
        if !valid {
            return false
        }
    }
    return true
}

func isValidHeaderValue(_ value: String) -> Bool {
    for byte in value.utf8 {
        if byte >= 0x80 {
            for scalar in value.unicodeScalars {
                let v = scalar.value
                let allowed = v == 0x09 || (v >= 0x20 && v <= 0x7E) || (v >= 0x80 && v <= 0xFF)
                if !allowed {
                    return false
                }
            }
            return true
        }
        if !(byte == 0x09 || (byte >= 0x20 && byte <= 0x7E)) {
            return false
        }
    }
    return true
}

func trimTrailingSlashes(_ value: String) -> String {
    let utf8 = value.utf8
    var end = utf8.endIndex
    while end > utf8.startIndex {
        let prev = utf8.index(before: end)
        if utf8[prev] != 0x2F {
            break
        }
        end = prev
    }
    if end == utf8.endIndex {
        return value
    }
    return String(decoding: utf8[utf8.startIndex..<end], as: UTF8.self)
}

func validateAndNormalizeBaseURL(_ raw: String) throws -> String {
    let trimmed = trimTrailingSlashes(trimWhitespace(raw))
    guard let url = URL(string: trimmed),
          let scheme = url.scheme?.lowercased(),
          (scheme == "http" || scheme == "https"),
          let host = url.host,
          !host.isEmpty else {
        throw TerraScaleError(
            kind: .invalid,
            code: "invalid_request",
            message: "Base URL must be a valid http or https URL."
        )
    }
    return trimmed
}

func pathSegmentProblem(_ segment: String) -> String? {
    let utf8 = segment.utf8
    let count = utf8.count
    if count == 0 {
        return "empty path segments are not allowed."
    }
    if count == 1 && utf8[utf8.startIndex] == 0x2E {
        return "'.' and '..' path segments are not allowed."
    }
    if count == 2 {
        let first = utf8.startIndex
        if utf8[first] == 0x2E && utf8[utf8.index(after: first)] == 0x2E {
            return "'.' and '..' path segments are not allowed."
        }
    }
    for byte in utf8 {
        if byte == 0x5C {
            return "backslashes are not allowed."
        }
        if byte <= 0x1F || byte == 0x7F {
            return "control characters are not allowed."
        }
    }
    return nil
}

func encodePathSegment(_ segment: String) throws -> String {
    if let problem = pathSegmentProblem(segment) {
        throw TerraScaleError(
            kind: .invalid,
            code: "validation_error",
            message: "Invalid path segment \(encodeJSONString(segment)): \(problem)"
        )
    }
    return percentEncodeRFC3986(segment)
}

func buildScopedPath(projectId: String?, segments: [String]) throws -> String {
    var capacity = 16
    if let projectId, !projectId.isEmpty {
        capacity += 10 + projectId.utf8.count
    }
    for segment in segments {
        capacity += 1 + segment.utf8.count
    }
    var out = ""
    out.reserveCapacity(capacity)
    if let projectId, !projectId.isEmpty {
        out.append("/projects/")
        out.append(try encodePathSegment(projectId))
    }
    for segment in segments {
        out.append("/")
        out.append(try encodePathSegment(segment))
    }
    return out
}

func appendPathSegment(_ basePath: String, segment: String) throws -> String {
    let encoded = try encodePathSegment(segment)
    var out = ""
    out.reserveCapacity(basePath.utf8.count + 1 + encoded.utf8.count)
    out.append(basePath)
    out.append("/")
    out.append(encoded)
    return out
}

func percentEncodedLength(_ value: String) -> Int {
    var length = 0
    for byte in value.utf8 {
        length += isUnreservedByte(byte) ? 1 : 3
    }
    return length
}

func encodedQueryLength(_ params: [(String, String)], stopAfter limit: Int) -> Int {
    var length = 0
    for index in 0..<params.count {
        if index > 0 {
            length += 1
        }
        let pair = params[index]
        length += percentEncodedLength(pair.0) + 1 + percentEncodedLength(pair.1)
        if length > limit {
            return length
        }
    }
    return length
}

func encodeQueryString(_ params: [(String, String)]) -> String {
    guard !params.isEmpty else {
        return ""
    }
    var out: [UInt8] = []
    var estimate = 1
    for pair in params {
        estimate += pair.0.utf8.count + pair.1.utf8.count + 2
    }
    out.reserveCapacity(estimate)
    out.append(0x3F)
    for index in 0..<params.count {
        if index > 0 {
            out.append(0x26)
        }
        let pair = params[index]
        appendPercentEncodedRFC3986(pair.0, to: &out)
        out.append(0x3D)
        appendPercentEncodedRFC3986(pair.1, to: &out)
    }
    return String(decoding: out, as: UTF8.self)
}

func buildRequestURL(baseURL: String, path: String, query: [(String, String)]) throws -> URL {
    let urlString: String
    if query.isEmpty {
        var combined = ""
        combined.reserveCapacity(baseURL.utf8.count + path.utf8.count)
        combined.append(baseURL)
        combined.append(path)
        urlString = combined
    } else {
        let queryString = encodeQueryString(query)
        var combined = ""
        combined.reserveCapacity(baseURL.utf8.count + path.utf8.count + queryString.utf8.count)
        combined.append(baseURL)
        combined.append(path)
        combined.append(queryString)
        urlString = combined
    }
    guard let url = URL(string: urlString) else {
        throw TerraScaleError(
            kind: .invalid,
            code: "invalid_request",
            message: "Constructed request URL is invalid."
        )
    }
    return url
}

func percentEncodeRFC3986(_ value: String) -> String {
    let utf8 = value.utf8
    var firstUnsafe: String.UTF8View.Index?
    var idx = utf8.startIndex
    while idx < utf8.endIndex {
        if !isUnreservedByte(utf8[idx]) {
            firstUnsafe = idx
            break
        }
        idx = utf8.index(after: idx)
    }
    guard let split = firstUnsafe else {
        return value
    }
    var out: [UInt8] = []
    out.reserveCapacity(utf8.count + 6)
    out.append(contentsOf: utf8[utf8.startIndex..<split])
    var cur = split
    while cur < utf8.endIndex {
        let byte = utf8[cur]
        if isUnreservedByte(byte) {
            out.append(byte)
        } else {
            out.append(0x25)
            out.append(hexTable[Int((byte >> 4) & 0x0F)])
            out.append(hexTable[Int(byte & 0x0F)])
        }
        cur = utf8.index(after: cur)
    }
    return String(decoding: out, as: UTF8.self)
}

func appendPercentEncodedRFC3986(_ value: String, to out: inout [UInt8]) {
    let utf8 = value.utf8
    var cleanStart = utf8.startIndex
    var idx = cleanStart
    while idx < utf8.endIndex {
        let byte = utf8[idx]
        if !isUnreservedByte(byte) {
            if cleanStart < idx {
                out.append(contentsOf: utf8[cleanStart..<idx])
            }
            out.append(0x25)
            out.append(hexTable[Int((byte >> 4) & 0x0F)])
            out.append(hexTable[Int(byte & 0x0F)])
            idx = utf8.index(after: idx)
            cleanStart = idx
        } else {
            idx = utf8.index(after: idx)
        }
    }
    if cleanStart < utf8.endIndex {
        out.append(contentsOf: utf8[cleanStart..<utf8.endIndex])
    }
}

@inline(__always)
private func isUnreservedByte(_ byte: UInt8) -> Bool {
    (byte >= 0x41 && byte <= 0x5A)
        || (byte >= 0x61 && byte <= 0x7A)
        || (byte >= 0x30 && byte <= 0x39)
        || byte == 0x2D
        || byte == 0x2E
        || byte == 0x5F
        || byte == 0x7E
}
