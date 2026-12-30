import FoundationEssentials


struct HostError: Decodable, Error {
    let code: String
    let message: String
    let retryable: Bool
}

enum GuestError: Error {
    case malformedFrame, expectedJSON, unauthorized, invalidParameter
}

struct Packet<Meta> {
    var meta: Meta
    var body = Data()
}

private struct Answer<T: Decodable>: Decodable {
    let result: T
    enum CodingKeys: CodingKey { case ok, result, error }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        guard try c.decode(Bool.self, forKey: .ok) else {
            throw try c.decode(HostError.self, forKey: .error)
        }
        result = try c.decode(T.self, forKey: .result)
    }
}

private func readFrame<T: Decodable>(_ count: Int32, _ read: (UnsafeMutableRawPointer) -> Void) throws -> Packet<T> {
    guard count >= 8 else { throw GuestError.malformedFrame }
    var data = Data(count: Int(count))
    data.withUnsafeMutableBytes { read($0.baseAddress!) }
    guard data[0] == 1 else { throw GuestError.expectedJSON }
    let length = data.withUnsafeBytes { UInt32(littleEndian: $0.loadUnaligned(fromByteOffset: 4, as: UInt32.self)) }
    guard length <= 1048576, Int(length) <= data.count - 8 else { throw GuestError.malformedFrame }
    let end = 8 + Int(length)
    return Packet(meta: try JSONDecoder().decode(T.self, from: data[8..<end]), body: Data(data[end...]))
}

private func frame<T: Encodable, R>(_ meta: T, _ body: Data, _ write: (UnsafeRawPointer, Int32) -> R) throws -> R {
    let bytes = try JSONEncoder().encode(meta)
    guard bytes.count <= 1048576, body.count <= 33554432 else { throw GuestError.malformedFrame }
    var data = Data([1, 0, 0, 0])
    withUnsafeBytes(of: UInt32(bytes.count).littleEndian) { data.append(contentsOf: $0) }
    data.append(bytes)
    data.append(body)
    return data.withUnsafeBytes { write($0.baseAddress!, Int32($0.count)) }
}

func hostCall<Input: Encodable, Output: Decodable>(_ host: (UnsafeRawPointer, Int32) -> Int32, _ input: Input, _ body: Data = Data(), as: Output.Type) throws -> Packet<Output> {
    let reply: Packet<Answer<Output>> = try readFrame(frame(input, body, host), responseRead)
    return Packet(meta: reply.meta.result, body: reply.body)
}

func invoke<Input: Decodable, Output: Encodable>(_ handler: (Packet<Input>) throws -> Packet<Output>) -> Int32 {
    defer { _ = fflush(nil) }
    do {
        let result = try handler(readFrame(inputLength(), inputRead))
        try frame(result.meta, result.body, outputWrite)
        return 0
    } catch {
        let message = (error as? HostError)?.code ?? String(describing: type(of: error))
        Data(message.utf8).withUnsafeBytes { errorWrite($0.baseAddress!, Int32($0.count)) }
        return 1
    }
}
