import Foundation

extension JSONValue {
    var isFinite: Bool {
        switch self {
        case .double(let value):
            return value.isFinite
        case .array(let values):
            return values.allSatisfy(\.isFinite)
        case .object(let map):
            return map.allSatisfy { $0.value.isFinite }
        case .null, .bool, .int, .string:
            return true
        }
    }

    func appendJSON(to out: inout [UInt8]) -> Bool {
        switch self {
        case .double(let value):
            return appendJSONNumber(value, to: &out)
        case .array(let values):
            out.append(0x5B)
            var first = true
            for value in values {
                if !first {
                    out.append(0x2C)
                }
                first = false
                guard value.appendJSON(to: &out) else {
                    return false
                }
            }
            out.append(0x5D)
            return true
        case .object(let map):
            return appendJSONObject(map, to: &out)
        case .null, .bool, .int, .string:
            return appendCanonicalJSON(to: &out)
        }
    }
}

extension FilterNode {
    var isFinite: Bool {
        value?.isFinite != false
            && children?.allSatisfy(\.isFinite) != false
            && relationFilter?.isFinite != false
            && args?.allSatisfy { $0.toJSONValue().isFinite } != false
    }

    func appendJSON(to out: inout [UInt8]) -> Bool {
        isFinite && appendCanonicalJSON(to: &out)
    }
}

func appendJSONObject(_ map: [String: JSONValue], to out: inout [UInt8]) -> Bool {
    out.append(0x7B)
    var first = true
    for (key, value) in map {
        if !first {
            out.append(0x2C)
        }
        first = false
        appendJSONString(key, to: &out)
        out.append(0x3A)
        guard value.appendJSON(to: &out) else {
            return false
        }
    }
    out.append(0x7D)
    return true
}

func appendJSONNumber(_ value: Double, to out: inout [UInt8]) -> Bool {
    guard value.isFinite else {
        return false
    }
    out.append(contentsOf: String(value).utf8)
    if out.count > 2, out[out.count - 1] == 0x30, out[out.count - 2] == 0x2E {
        out.removeLast(2)
    }
    return true
}

struct JSONObjectWriter {
    var bytes: [UInt8] = [0x7B]
    private var first = true

    init(capacity: Int = 256) {
        bytes.reserveCapacity(capacity)
    }

    mutating func key(_ name: StaticString) {
        if !first {
            bytes.append(0x2C)
        }
        first = false
        bytes.append(0x22)
        name.withUTF8Buffer { bytes.append(contentsOf: $0) }
        bytes.append(0x22)
        bytes.append(0x3A)
    }

    mutating func string(_ name: StaticString, _ value: String?) {
        if let value {
            key(name)
            appendJSONString(value, to: &bytes)
        }
    }

    mutating func int(_ name: StaticString, _ value: Int?) {
        if let value {
            key(name)
            appendInt64ASCII(Int64(value), to: &bytes)
        }
    }

    mutating func bool(_ name: StaticString, _ value: Bool?) {
        if let value {
            key(name)
            bytes.append(contentsOf: (value ? "true" : "false").utf8)
        }
    }

    mutating func filter(_ name: StaticString, _ value: FilterNode?) -> Bool {
        guard let value else {
            return true
        }
        key(name)
        return value.appendJSON(to: &bytes)
    }

    mutating func list<V>(_ name: StaticString, _ values: [V]?, _ append: (V, inout [UInt8]) -> Bool) -> Bool {
        guard let values else {
            return true
        }
        key(name)
        bytes.append(0x5B)
        for index in values.indices {
            if index > 0 {
                bytes.append(0x2C)
            }
            guard append(values[index], &bytes) else {
                return false
            }
        }
        bytes.append(0x5D)
        return true
    }

    mutating func finish() -> Data {
        bytes.append(0x7D)
        return Data(bytes)
    }
}

extension IncludeSpec {
    func appendJSON(to out: inout [UInt8]) -> Bool {
        var writer = JSONObjectWriter(capacity: 64)
        writer.string("relation", relation)
        writer.string("as", self.as)
        guard writer.filter("where", self.where),
              writer.list("sort", sort, { $0.toJSONValue().appendJSON(to: &$1) }),
              writer.list("include", include, { $0.appendJSON(to: &$1) }) else {
            return false
        }
        writer.int("limit", limit)
        out.append(contentsOf: writer.finish())
        return true
    }
}

func encodeQueryBody(_ request: QueryRequest) -> Data? {
    var writer = JSONObjectWriter()
    guard writer.filter("where", request.where),
          writer.list("sort", request.sort, { $0.toJSONValue().appendJSON(to: &$1) }),
          writer.list("include", request.include, { $0.appendJSON(to: &$1) }) else {
        return nil
    }
    if request.select != nil || request.computed != nil {
        let fields = (request.select ?? []).map { JSONValue.string($0) } + (request.computed ?? []).map { $0.toJSONValue() }
        guard writer.list("select", fields, { $0.appendJSON(to: &$1) }) else {
            return nil
        }
    }
    writer.int("limit", request.limit)
    writer.int("offset", request.offset)
    writer.string("cursor", request.cursor)
    writer.bool("includeTotal", request.includeTotal)
    return writer.finish()
}
