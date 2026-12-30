import Foundation

private let maxFastJSONDepth = 100

struct JSONReaderRefusal: Error {}

struct JSONReader {
    private let bytes: [UInt8]
    private var index = 0
    private var depth = 0

    init(_ data: Data) {
        bytes = [UInt8](data)
    }

    mutating func finish() throws {
        skipWhitespace()
        guard index == bytes.count else {
            throw JSONReaderRefusal()
        }
    }

    mutating func value() throws -> JSONValue {
        switch try peek() {
        case 0x22:
            return .string(try string())
        case 0x7B:
            var map: [String: JSONValue] = [:]
            try object { reader, key in
                guard map.updateValue(try reader.value(), forKey: key) == nil else {
                    throw JSONReaderRefusal()
                }
            }
            return .object(map)
        case 0x5B:
            var items: [JSONValue] = []
            try array { reader in
                items.append(try reader.value())
            }
            return .array(items)
        case 0x74:
            try literal("true")
            return .bool(true)
        case 0x66:
            try literal("false")
            return .bool(false)
        case 0x6E:
            try literal("null")
            return .null
        default:
            return try number()
        }
    }

    mutating func skipValue() throws -> ArraySlice<UInt8> {
        _ = try peek()
        let start = index
        var nested = 0
        while index < bytes.count {
            let byte = bytes[index]
            switch byte {
            case 0x22:
                index += 1
                while index < bytes.count, bytes[index] != 0x22 {
                    index += bytes[index] == 0x5C ? 2 : 1
                }
                index += 1
            case 0x7B, 0x5B:
                nested += 1
                index += 1
                continue
            case 0x7D, 0x5D:
                guard nested > 0 else { return bytes[start..<index] }
                nested -= 1
                index += 1
            case 0x2C where nested == 0:
                return bytes[start..<index]
            default:
                index += 1
                continue
            }
            if nested == 0 {
                guard index <= bytes.count else { break }
                return bytes[start..<index]
            }
        }
        throw JSONReaderRefusal()
    }

    mutating func null() throws -> Bool {
        guard try peek() == 0x6E else {
            return false
        }
        try literal("null")
        return true
    }

    mutating func int() throws -> Int {
        guard case .int(let value) = try number(), let result = Int(exactly: value) else {
            throw JSONReaderRefusal()
        }
        return result
    }

    mutating func bool() throws -> Bool {
        if try peek() == 0x74 {
            try literal("true")
            return true
        }
        try literal("false")
        return false
    }

    mutating func double() throws -> Double {
        switch try number() {
        case .int(let value):
            guard value.magnitude <= 1 << 53 else {
                throw JSONReaderRefusal()
            }
            return Double(value)
        case .double(let value):
            return value
        default:
            throw JSONReaderRefusal()
        }
    }

    mutating func object(_ field: (inout JSONReader, String) throws -> Void) throws {
        try open(0x7B)
        if try peek() == 0x7D {
            close()
            return
        }
        while true {
            let key = try string()
            guard try peek() == 0x3A else {
                throw JSONReaderRefusal()
            }
            index += 1
            try field(&self, key)
            if try next(before: 0x7D) {
                return
            }
        }
    }

    mutating func array(_ item: (inout JSONReader) throws -> Void) throws {
        try open(0x5B)
        if try peek() == 0x5D {
            close()
            return
        }
        while true {
            try item(&self)
            if try next(before: 0x5D) {
                return
            }
        }
    }

    mutating func string() throws -> String {
        guard try peek() == 0x22 else {
            throw JSONReaderRefusal()
        }
        index += 1
        let start = index
        var ascii = true
        while index < bytes.count {
            let byte = bytes[index]
            if byte == 0x22 {
                let text = try decode(bytes[start..<index], ascii: ascii)
                index += 1
                return text
            }
            if byte == 0x5C {
                return try escapedString(from: start)
            }
            guard byte >= 0x20 else {
                throw JSONReaderRefusal()
            }
            if byte >= 0x80 {
                ascii = false
            }
            index += 1
        }
        throw JSONReaderRefusal()
    }

    private func decode(_ slice: ArraySlice<UInt8>, ascii: Bool) throws -> String {
        let text = String(decoding: slice, as: UTF8.self)
        guard ascii || text.utf8.elementsEqual(slice) else {
            throw JSONReaderRefusal()
        }
        return text
    }

    private mutating func escapedString(from start: Int) throws -> String {
        var out = Array(bytes[start..<index])
        while index < bytes.count {
            let byte = bytes[index]
            index += 1
            if byte == 0x22 {
                return try decode(out[...], ascii: false)
            }
            guard byte >= 0x20 else {
                throw JSONReaderRefusal()
            }
            guard byte == 0x5C else {
                out.append(byte)
                continue
            }
            guard index < bytes.count else {
                throw JSONReaderRefusal()
            }
            let escape = bytes[index]
            index += 1
            switch escape {
            case 0x22, 0x5C, 0x2F:
                out.append(escape)
            case 0x62:
                out.append(0x08)
            case 0x66:
                out.append(0x0C)
            case 0x6E:
                out.append(0x0A)
            case 0x72:
                out.append(0x0D)
            case 0x74:
                out.append(0x09)
            case 0x75:
                out.append(contentsOf: String(Character(try unicodeEscape())).utf8)
            default:
                throw JSONReaderRefusal()
            }
        }
        throw JSONReaderRefusal()
    }

    private mutating func unicodeEscape() throws -> Unicode.Scalar {
        var code = try hexUnit()
        if (0xD800..<0xDC00).contains(code) {
            guard index + 1 < bytes.count, bytes[index] == 0x5C, bytes[index + 1] == 0x75 else {
                throw JSONReaderRefusal()
            }
            index += 2
            let low = try hexUnit()
            guard (0xDC00..<0xE000).contains(low) else {
                throw JSONReaderRefusal()
            }
            code = 0x10000 + ((code - 0xD800) << 10) + (low - 0xDC00)
        }
        guard let scalar = Unicode.Scalar(code) else {
            throw JSONReaderRefusal()
        }
        return scalar
    }

    private mutating func hexUnit() throws -> UInt32 {
        guard index + 4 <= bytes.count else {
            throw JSONReaderRefusal()
        }
        var code: UInt32 = 0
        for _ in 0..<4 {
            let byte = bytes[index]
            let digit: UInt8
            switch byte {
            case 0x30...0x39:
                digit = byte - 0x30
            case 0x41...0x46:
                digit = byte - 0x37
            case 0x61...0x66:
                digit = byte - 0x57
            default:
                throw JSONReaderRefusal()
            }
            code = code << 4 | UInt32(digit)
            index += 1
        }
        return code
    }

    private mutating func number() throws -> JSONValue {
        _ = try peek()
        let start = index
        let negative = bytes[index] == 0x2D
        if negative {
            index += 1
        }
        let first = index
        var whole: Int64 = 0
        var exact = true
        while index < bytes.count, bytes[index] &- 0x30 <= 9 {
            let digit = Int64(bytes[index] - 0x30)
            let (scaled, overflowed) = whole.multipliedReportingOverflow(by: 10)
            let (sum, carried) = scaled.subtractingReportingOverflow(digit)
            exact = exact && !overflowed && !carried
            whole = sum
            index += 1
        }
        let digits = index - first
        guard digits > 0, digits == 1 || bytes[first] != 0x30 else {
            throw JSONReaderRefusal()
        }
        var real = false
        if index < bytes.count, bytes[index] == 0x2E {
            real = true
            index += 1
            try skipDigits()
        }
        if index < bytes.count, bytes[index] | 0x20 == 0x65 {
            real = true
            index += 1
            if index < bytes.count, bytes[index] == 0x2B || bytes[index] == 0x2D {
                index += 1
            }
            try skipDigits()
        }
        let text = bytes[start..<index]
        if real {
            if let value = Double(String(decoding: text, as: UTF8.self)), value.isFinite, value.rounded(.towardZero) != value {
                return .double(value)
            }
        } else if exact, whole != 0 || !negative {
            if negative {
                return .int(whole)
            }
            if whole != Int64.min {
                return .int(-whole)
            }
        }
        guard let value = try JSONDecoder().decode([JSONValue].self, from: Data([0x5B] + text + [0x5D])).first else {
            throw JSONReaderRefusal()
        }
        return value
    }

    private mutating func skipDigits() throws {
        let start = index
        while index < bytes.count, bytes[index] &- 0x30 <= 9 {
            index += 1
        }
        guard index > start else {
            throw JSONReaderRefusal()
        }
    }

    private mutating func literal(_ text: StaticString) throws {
        let end = index + text.utf8CodeUnitCount
        let matches = text.withUTF8Buffer { expected in
            end <= bytes.count && bytes[index..<end].elementsEqual(expected)
        }
        guard matches else {
            throw JSONReaderRefusal()
        }
        index = end
    }

    private mutating func open(_ byte: UInt8) throws {
        guard try peek() == byte, depth < maxFastJSONDepth else {
            throw JSONReaderRefusal()
        }
        depth += 1
        index += 1
    }

    private mutating func close() {
        depth -= 1
        index += 1
    }

    private mutating func next(before end: UInt8) throws -> Bool {
        let byte = try peek()
        if byte == end {
            close()
            return true
        }
        guard byte == 0x2C else {
            throw JSONReaderRefusal()
        }
        index += 1
        return false
    }

    private mutating func peek() throws -> UInt8 {
        skipWhitespace()
        guard index < bytes.count else {
            throw JSONReaderRefusal()
        }
        return bytes[index]
    }

    private mutating func skipWhitespace() {
        while index < bytes.count {
            let byte = bytes[index]
            guard byte == 0x20 || byte == 0x0A || byte == 0x0D || byte == 0x09 else {
                return
            }
            index += 1
        }
    }
}

protocol JSONReadable {
    static var isReadable: Bool { get }
    static func read(from reader: inout JSONReader) throws -> Self
}

extension JSONReadable {
    static var isReadable: Bool { true }
}

func decodeJSON<R: Decodable>(_ type: R.Type, from data: Data) throws -> R {
    if let readable = type as? any JSONReadable.Type, readable.isReadable, let value = try? readJSON(readable, from: data) as? R {
        return value
    }
    return try JSONDecoder().decode(type, from: data)
}

private func readJSON<R: JSONReadable>(_ type: R.Type, from data: Data) throws -> R {
    var reader = JSONReader(data)
    let value = try R.read(from: &reader)
    try reader.finish()
    return value
}

extension JSONReader {
    mutating func set<V>(_ field: inout V?, _ read: (inout JSONReader) throws -> V) throws {
        guard field == nil else {
            throw JSONReaderRefusal()
        }
        if try null() {
            return
        }
        field = try read(&self)
    }

    mutating func list<V>(_ read: (inout JSONReader) throws -> V) throws -> [V] {
        var items: [V] = []
        try array { reader in
            items.append(try read(&reader))
        }
        return items
    }
}

func requireField<V>(_ field: V?) throws -> V {
    guard let field else {
        throw JSONReaderRefusal()
    }
    return field
}

extension StoredDocument: JSONReadable {
    static var isReadable: Bool { T.self == [String: JSONValue].self }

    static func read(from reader: inout JSONReader) throws -> StoredDocument<T> {
        var id: String?
        var createdAt: String?
        var updatedAt: String?
        var data: T?
        var score: Double?
        try reader.object { reader, key in
            switch key {
            case "id":
                try reader.set(&id) { try $0.string() }
            case "createdAt":
                try reader.set(&createdAt) { try $0.string() }
            case "updatedAt":
                try reader.set(&updatedAt) { try $0.string() }
            case "data":
                try reader.set(&data) { reader in
                    guard case .object(let object) = try reader.value(), let map = object as? T else {
                        throw JSONReaderRefusal()
                    }
                    return map
                }
            case "score":
                try reader.set(&score) { try $0.double() }
            default:
                _ = try reader.value()
            }
        }
        return StoredDocument(
            id: try requireField(id),
            createdAt: try requireField(createdAt),
            updatedAt: try requireField(updatedAt),
            data: try requireField(data),
            score: score
        )
    }
}

extension QueryResponse: JSONReadable {
    static var isReadable: Bool { StoredDocument<T>.isReadable }

    static func read(from reader: inout JSONReader) throws -> QueryResponse<T> {
        var items: [StoredDocument<T>]?
        var total: Int?
        var limit: Int?
        var offset: Int?
        var nextCursor: String?
        try reader.object { reader, key in
            switch key {
            case "items":
                try reader.set(&items) { try $0.list(StoredDocument<T>.read) }
            case "total":
                try reader.set(&total) { try $0.int() }
            case "limit":
                try reader.set(&limit) { try $0.int() }
            case "offset":
                try reader.set(&offset) { try $0.int() }
            case "nextCursor":
                try reader.set(&nextCursor) { try $0.string() }
            default:
                _ = try reader.value()
            }
        }
        return QueryResponse(
            items: try requireField(items),
            total: try requireField(total),
            limit: try requireField(limit),
            offset: try requireField(offset),
            nextCursor: nextCursor
        )
    }
}
