import Foundation

extension QueueSent: JSONReadable {
    static func read(from reader: inout JSONReader) throws -> QueueSent {
        var id: String?
        var duplicate: Bool?
        var replaced: String?
        try reader.object { reader, key in
            switch key {
            case "id":
                try reader.set(&id) { try $0.string() }
            case "duplicate":
                try reader.set(&duplicate) { try $0.bool() }
            case "replaced":
                try reader.set(&replaced) { try $0.string() }
            default:
                _ = try reader.skipValue()
            }
        }
        return QueueSent(id: try requireField(id), duplicate: try requireField(duplicate), replaced: replaced)
    }
}

extension QueueBatchSent: JSONReadable {
    static func read(from reader: inout JSONReader) throws -> QueueBatchSent {
        var messages: [QueueSent]?
        try reader.object { reader, key in
            if key == "messages" {
                try reader.set(&messages) { try $0.list(QueueSent.read) }
            } else {
                _ = try reader.skipValue()
            }
        }
        return QueueBatchSent(messages: try requireField(messages))
    }
}

extension QueueMutation: JSONReadable {
    static func read(from reader: inout JSONReader) throws -> QueueMutation {
        var id: String?
        var expiresAt: String?
        try reader.object { reader, key in
            switch key {
            case "id":
                try reader.set(&id) { try $0.string() }
            case "expiresAt":
                try reader.set(&expiresAt) { try $0.string() }
            default:
                _ = try reader.skipValue()
            }
        }
        return QueueMutation(id: try requireField(id), expiresAt: expiresAt)
    }
}

extension QueueAckBatchResponse: JSONReadable {
    static func read(from reader: inout JSONReader) throws -> QueueAckBatchResponse {
        var acknowledged: Int?
        var lost: [String]?
        try reader.object { reader, key in
            switch key {
            case "acknowledged":
                try reader.set(&acknowledged) { try $0.int() }
            case "lost":
                try reader.set(&lost) { try $0.list { try $0.string() } }
            default:
                _ = try reader.skipValue()
            }
        }
        return QueueAckBatchResponse(acknowledged: try requireField(acknowledged), lost: try requireField(lost))
    }
}

struct RawQueueDelivery<T: Codable & Sendable>: Codable, Sendable {
    let id: String
    let body: T
    let group: String?
    let tenant: String?
    let attempt: Int
    let enqueuedAt: String
    let lease: String
    let expiresAt: String
}

struct RawQueueReceiveResponse<T: Codable & Sendable>: Codable, Sendable {
    let messages: [RawQueueDelivery<T>]
    let acknowledged: Int?
    let lost: [String]?
}

private struct DeliveryHead {
    var id: String?
    var group: String?
    var tenant: String?
    var attempt: Int?
    var enqueuedAt: String?
    var lease: String?
    var expiresAt: String?

    mutating func read<B>(from reader: inout JSONReader, body: (inout JSONReader) throws -> B) throws -> B {
        var parsed: B?
        try reader.object { reader, key in
            switch key {
            case "id":
                try reader.set(&id) { try $0.string() }
            case "body":
                guard parsed == nil else { throw JSONReaderRefusal() }
                parsed = try body(&reader)
            case "group":
                try reader.set(&group) { try $0.string() }
            case "tenant":
                try reader.set(&tenant) { try $0.string() }
            case "attempt":
                try reader.set(&attempt) { try $0.int() }
            case "enqueuedAt":
                try reader.set(&enqueuedAt) { try $0.string() }
            case "lease":
                try reader.set(&lease) { try $0.string() }
            case "expiresAt":
                try reader.set(&expiresAt) { try $0.string() }
            default:
                _ = try reader.skipValue()
            }
        }
        return try requireField(parsed)
    }

    func delivery<T>(_ body: T) throws -> RawQueueDelivery<T> {
        RawQueueDelivery(
            id: try requireField(id),
            body: body,
            group: group,
            tenant: tenant,
            attempt: try requireField(attempt),
            enqueuedAt: try requireField(enqueuedAt),
            lease: try requireField(lease),
            expiresAt: try requireField(expiresAt)
        )
    }
}

extension RawQueueReceiveResponse: JSONReadable {
    static func read(from reader: inout JSONReader) throws -> RawQueueReceiveResponse<T> {
        var messages: [RawQueueDelivery<T>]?
        var acknowledged: Int?
        var lost: [String]?
        try reader.object { reader, key in
            switch key {
            case "messages":
                try reader.set(&messages, readDeliveries)
            case "acknowledged":
                try reader.set(&acknowledged) { try $0.int() }
            case "lost":
                try reader.set(&lost) { try $0.list { try $0.string() } }
            default:
                _ = try reader.skipValue()
            }
        }
        return RawQueueReceiveResponse(messages: try requireField(messages), acknowledged: acknowledged, lost: lost)
    }

    private static func readDeliveries(_ reader: inout JSONReader) throws -> [RawQueueDelivery<T>] {
        if T.self == JSONValue.self {
            return try reader.list { reader in
                var head = DeliveryHead()
                guard let body = try head.read(from: &reader, body: { try $0.value() }) as? T else {
                    throw JSONReaderRefusal()
                }
                return try head.delivery(body)
            }
        }
        var heads: [DeliveryHead] = []
        var bodies: [UInt8] = [0x5B]
        try reader.array { reader in
            var head = DeliveryHead()
            let body = try head.read(from: &reader) { try $0.skipValue() }
            if !heads.isEmpty {
                bodies.append(0x2C)
            }
            bodies.append(contentsOf: body)
            heads.append(head)
        }
        bodies.append(0x5D)
        let parsed = try JSONDecoder().decode([T].self, from: Data(bodies))
        guard parsed.count == heads.count else {
            throw JSONReaderRefusal()
        }
        return try zip(heads, parsed).map { try $0.delivery($1) }
    }
}
