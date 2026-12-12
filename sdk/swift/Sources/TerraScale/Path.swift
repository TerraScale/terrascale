import Foundation

func isValidHeaderName(_ name: String) -> Bool {
    guard !name.isEmpty else {
        return false
    }
    for byte in name.utf8 {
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
    for scalar in value.unicodeScalars {
        let v = scalar.value
        let allowed = v == 0x09 || (v >= 0x20 && v <= 0x7E) || (v >= 0x80 && v <= 0xFF)
        if !allowed {
            return false
        }
    }
    return true
}

func trimTrailingSlashes(_ value: String) -> String {
    var result = value
    while result.hasSuffix("/") {
        result.removeLast()
    }
    return result
}

func validateAndNormalizeBaseURL(_ raw: String) throws -> String {
    let trimmed = trimTrailingSlashes(raw.trimmingCharacters(in: .whitespacesAndNewlines))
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
    if segment.isEmpty {
        return "empty path segments are not allowed."
    }
    if segment == "." || segment == ".." {
        return "'.' and '..' path segments are not allowed."
    }
    if segment.contains("\\") {
        return "backslashes are not allowed."
    }
    for scalar in segment.unicodeScalars {
        if scalar.value <= 0x1F || scalar.value == 0x7F {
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
    var allSegments: [String] = []
    if let projectId, !projectId.isEmpty {
        allSegments.append("projects")
        allSegments.append(projectId)
    }
    allSegments.append(contentsOf: segments)
    let encoded = try allSegments.map { try encodePathSegment($0) }
    return "/" + encoded.joined(separator: "/")
}

func appendPathSegment(_ basePath: String, segment: String) throws -> String {
    "\(basePath)/\(try encodePathSegment(segment))"
}

func encodeQueryString(_ params: [(String, String)]) -> String {
    guard !params.isEmpty else {
        return ""
    }
    let pairs = params.map { "\(percentEncodeRFC3986($0.0))=\(percentEncodeRFC3986($0.1))" }
    return "?" + pairs.joined(separator: "&")
}

func buildRequestURL(baseURL: String, path: String, query: [(String, String)]) throws -> URL {
    let urlString = "\(baseURL)\(path)\(encodeQueryString(query))"
    guard let url = URL(string: urlString) else {
        throw TerraScaleError(
            kind: .invalid,
            code: "invalid_request",
            message: "Constructed request URL is invalid."
        )
    }
    return url
}

private let hexTable: [UInt8] = Array("0123456789ABCDEF".utf8)

func percentEncodeRFC3986(_ value: String) -> String {
    var out: [UInt8] = []
    out.reserveCapacity(value.utf8.count)
    for byte in value.utf8 {
        if isUnreservedByte(byte) {
            out.append(byte)
        } else {
            out.append(0x25)
            out.append(hexTable[Int((byte >> 4) & 0x0F)])
            out.append(hexTable[Int(byte & 0x0F)])
        }
    }
    return String(decoding: out, as: UTF8.self)
}

private func isUnreservedByte(_ byte: UInt8) -> Bool {
    (byte >= 0x41 && byte <= 0x5A)
        || (byte >= 0x61 && byte <= 0x7A)
        || (byte >= 0x30 && byte <= 0x39)
        || byte == 0x2D
        || byte == 0x2E
        || byte == 0x5F
        || byte == 0x7E
}
