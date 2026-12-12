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
        switch self {
        case .null:
            return "null"
        case .bool(let value):
            return value ? "true" : "false"
        case .int(let value):
            return String(value)
        case .double(let value):
            return value.isFinite ? String(value) : "null"
        case .string(let value):
            return encodeJSONString(value)
        case .array(let values):
            var parts: [String] = []
            parts.reserveCapacity(values.count)
            for item in values {
                guard let encoded = item.canonicalJSONString() else {
                    return nil
                }
                parts.append(encoded)
            }
            return "[\(parts.joined(separator: ","))]"
        case .object(let map):
            let sortedKeys = map.keys.sorted()
            var parts: [String] = []
            parts.reserveCapacity(sortedKeys.count)
            for key in sortedKeys {
                guard let value = map[key], let encoded = value.canonicalJSONString() else {
                    return nil
                }
                parts.append("\(encodeJSONString(key)):\(encoded)")
            }
            return "{\(parts.joined(separator: ","))}"
        }
    }
}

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

func formatISO8601Date(_ date: Date) -> String {
    let formatter = ISO8601DateFormatter()
    formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
    formatter.timeZone = TimeZone(secondsFromGMT: 0)
    return formatter.string(from: date)
}

func encodeJSONString(_ text: String) -> String {
    var result = "\""
    for scalar in text.unicodeScalars {
        switch scalar.value {
        case 0x22:
            result.append("\\\"")
        case 0x5C:
            result.append("\\\\")
        case 0x08:
            result.append("\\b")
        case 0x0C:
            result.append("\\f")
        case 0x0A:
            result.append("\\n")
        case 0x0D:
            result.append("\\r")
        case 0x09:
            result.append("\\t")
        case 0x00...0x1F:
            result.append(String(format: "\\u%04x", scalar.value))
        default:
            result.unicodeScalars.append(scalar)
        }
    }
    result.append("\"")
    return result
}
