import Foundation

public enum JSONValue: Sendable, Equatable, Codable {
    case null
    case bool(Bool)
    case int(Int64)
    case double(Double)
    case string(String)
    case array([JSONValue])
    case object([String: JSONValue])

    public init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        if container.decodeNil() {
            self = .null
        } else if let value = try? container.decode(Bool.self) {
            self = .bool(value)
        } else if let value = try? container.decode(Int64.self) {
            self = .int(value)
        } else if let value = try? container.decode(Double.self) {
            self = .double(value)
        } else if let value = try? container.decode(String.self) {
            self = .string(value)
        } else if let value = try? container.decode([JSONValue].self) {
            self = .array(value)
        } else if let value = try? container.decode([String: JSONValue].self) {
            self = .object(value)
        } else {
            throw DecodingError.dataCorruptedError(
                in: container,
                debugDescription: "Unsupported JSON value."
            )
        }
    }

    public func encode(to encoder: Encoder) throws {
        var container = encoder.singleValueContainer()
        switch self {
        case .null:
            try container.encodeNil()
        case .bool(let value):
            try container.encode(value)
        case .int(let value):
            try container.encode(value)
        case .double(let value):
            try container.encode(value)
        case .string(let value):
            try container.encode(value)
        case .array(let value):
            try container.encode(value)
        case .object(let value):
            try container.encode(value)
        }
    }

    public static func date(_ value: Date) -> JSONValue {
        .string(formatISO8601Date(value))
    }

    public var stringValue: String? {
        if case .string(let value) = self {
            return value
        }
        return nil
    }

    public var boolValue: Bool? {
        if case .bool(let value) = self {
            return value
        }
        return nil
    }

    public var intValue: Int64? {
        if case .int(let value) = self {
            return value
        }
        return nil
    }

    public var doubleValue: Double? {
        switch self {
        case .double(let value):
            return value
        case .int(let value):
            return Double(value)
        default:
            return nil
        }
    }

    public var arrayValue: [JSONValue]? {
        if case .array(let value) = self {
            return value
        }
        return nil
    }

    public var objectValue: [String: JSONValue]? {
        if case .object(let value) = self {
            return value
        }
        return nil
    }

    public func canonicalJSONString() -> String? {
        var out: [UInt8] = []
        out.reserveCapacity(32)
        guard appendCanonicalJSON(to: &out) else {
            return nil
        }
        return String(decoding: out, as: UTF8.self)
    }

    func appendCanonicalJSON(to out: inout [UInt8]) -> Bool {
        switch self {
        case .null:
            out.append(contentsOf: jsonNullBytes)
            return true
        case .bool(let value):
            out.append(contentsOf: value ? jsonTrueBytes : jsonFalseBytes)
            return true
        case .int(let value):
            appendInt64ASCII(value, to: &out)
            return true
        case .double(let value):
            if value.isFinite {
                out.append(contentsOf: String(value).utf8)
            } else {
                out.append(contentsOf: jsonNullBytes)
            }
            return true
        case .string(let value):
            appendJSONString(value, to: &out)
            return true
        case .array(let values):
            out.append(0x5B)
            for index in 0..<values.count {
                if index > 0 {
                    out.append(0x2C)
                }
                if !values[index].appendCanonicalJSON(to: &out) {
                    return false
                }
            }
            out.append(0x5D)
            return true
        case .object(let map):
            out.append(0x7B)
            let count = map.count
            if count == 1, let pair = map.first {
                appendJSONString(pair.key, to: &out)
                out.append(0x3A)
                if !pair.value.appendCanonicalJSON(to: &out) {
                    return false
                }
            } else if count == 2 {
                var iterator = map.makeIterator()
                if let first = iterator.next(), let second = iterator.next() {
                    let ordered = first.key <= second.key ? (first, second) : (second, first)
                    appendJSONString(ordered.0.key, to: &out)
                    out.append(0x3A)
                    if !ordered.0.value.appendCanonicalJSON(to: &out) {
                        return false
                    }
                    out.append(0x2C)
                    appendJSONString(ordered.1.key, to: &out)
                    out.append(0x3A)
                    if !ordered.1.value.appendCanonicalJSON(to: &out) {
                        return false
                    }
                }
            } else if count > 2 {
                let sortedKeys = map.keys.sorted()
                for index in 0..<sortedKeys.count {
                    let key = sortedKeys[index]
                    guard let value = map[key] else {
                        return false
                    }
                    if index > 0 {
                        out.append(0x2C)
                    }
                    appendJSONString(key, to: &out)
                    out.append(0x3A)
                    if !value.appendCanonicalJSON(to: &out) {
                        return false
                    }
                }
            }
            out.append(0x7D)
            return true
        }
    }
}

private let jsonNullBytes: [UInt8] = Array("null".utf8)
private let jsonTrueBytes: [UInt8] = Array("true".utf8)
private let jsonFalseBytes: [UInt8] = Array("false".utf8)
private let lowerHexTable: [UInt8] = Array("0123456789abcdef".utf8)

extension JSONValue: ExpressibleByNilLiteral {
    public init(nilLiteral: ()) {
        self = .null
    }
}

extension JSONValue: ExpressibleByBooleanLiteral {
    public init(booleanLiteral value: Bool) {
        self = .bool(value)
    }
}

extension JSONValue: ExpressibleByIntegerLiteral {
    public init(integerLiteral value: Int64) {
        self = .int(value)
    }
}

extension JSONValue: ExpressibleByFloatLiteral {
    public init(floatLiteral value: Double) {
        self = .double(value)
    }
}

extension JSONValue: ExpressibleByStringLiteral {
    public init(stringLiteral value: String) {
        self = .string(value)
    }
}

extension JSONValue: ExpressibleByArrayLiteral {
    public init(arrayLiteral elements: JSONValue...) {
        self = .array(elements)
    }
}

extension JSONValue: ExpressibleByDictionaryLiteral {
    public init(dictionaryLiteral elements: (String, JSONValue)...) {
        var map: [String: JSONValue] = [:]
        map.reserveCapacity(elements.count)
        for (key, value) in elements {
            map[key] = value
        }
        self = .object(map)
    }
}

private final class ISO8601FormatterBox: @unchecked Sendable {
    private let lock = NSLock()
    private let formatter: ISO8601DateFormatter

    init() {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        formatter.timeZone = TimeZone(secondsFromGMT: 0)
        self.formatter = formatter
    }

    func string(from date: Date) -> String {
        lock.lock()
        defer { lock.unlock() }
        return formatter.string(from: date)
    }
}

private let sharedISO8601Formatter = ISO8601FormatterBox()

func formatISO8601Date(_ date: Date) -> String {
    sharedISO8601Formatter.string(from: date)
}

func appendJSONString(_ text: String, to out: inout [UInt8]) {
    let utf8 = text.utf8
    out.append(0x22)
    var cleanStart = utf8.startIndex
    var idx = cleanStart
    while idx < utf8.endIndex {
        let byte = utf8[idx]
        if byte == 0x22 || byte == 0x5C || byte < 0x20 {
            if cleanStart < idx {
                out.append(contentsOf: utf8[cleanStart..<idx])
            }
            switch byte {
            case 0x22:
                out.append(0x5C)
                out.append(0x22)
            case 0x5C:
                out.append(0x5C)
                out.append(0x5C)
            case 0x08:
                out.append(0x5C)
                out.append(0x62)
            case 0x0C:
                out.append(0x5C)
                out.append(0x66)
            case 0x0A:
                out.append(0x5C)
                out.append(0x6E)
            case 0x0D:
                out.append(0x5C)
                out.append(0x72)
            case 0x09:
                out.append(0x5C)
                out.append(0x74)
            default:
                out.append(0x5C)
                out.append(0x75)
                out.append(0x30)
                out.append(0x30)
                out.append(lowerHexTable[Int((byte >> 4) & 0x0F)])
                out.append(lowerHexTable[Int(byte & 0x0F)])
            }
            idx = utf8.index(after: idx)
            cleanStart = idx
        } else {
            idx = utf8.index(after: idx)
        }
    }
    if cleanStart < utf8.endIndex {
        out.append(contentsOf: utf8[cleanStart..<utf8.endIndex])
    }
    out.append(0x22)
}

func encodeJSONString(_ text: String) -> String {
    var out: [UInt8] = []
    out.reserveCapacity(text.utf8.count + 2)
    appendJSONString(text, to: &out)
    return String(decoding: out, as: UTF8.self)
}
