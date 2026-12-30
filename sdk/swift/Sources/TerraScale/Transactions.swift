import Foundation

func sendTransaction(
    transport: TerraScaleTransport,
    projectId: String?,
    database: String,
    operations: [TransactionOperation],
    returnDocuments: Bool,
    options: RequestOptions?
) async throws -> TransactionResponse {
    try await transport.sendJSON(
        method: "POST",
        path: try buildScopedPath(projectId: projectId, segments: ["databases", database, "transactions"]),
        bodyData: try encodeTransactionBody(operations, returnDocuments: returnDocuments),
        idempotent: false,
        options: options,
        as: TransactionResponse.self
    )
}

func encodeTransactionBody(_ operations: [TransactionOperation], returnDocuments: Bool) throws -> Data {
    guard !operations.isEmpty else {
        throw transactionInvalid("Transaction operations must not be empty.")
    }
    var out: [UInt8] = []
    out.reserveCapacity(64 + operations.count * 192)
    out.append(contentsOf: "{\"operations\":[".utf8)
    for index in operations.indices {
        let operation = operations[index]
        if operation.op == .check {
            guard let id = operation.id, !isBlankString(id) else {
                throw transactionInvalid("Transaction operation \(index): check requires a non-empty document id.")
            }
            guard let version = operation.ifUpdatedAt, !isBlankString(version) else {
                throw transactionInvalid("Transaction operation \(index): check requires the updatedAt of the document in ifUpdatedAt.")
            }
        }
        out.append(contentsOf: (index == 0 ? "{\"op\":" : ",{\"op\":").utf8)
        appendJSONString(operation.op.rawValue, to: &out)
        out.append(contentsOf: ",\"collection\":".utf8)
        appendJSONString(operation.collection, to: &out)
        if let id = operation.id {
            out.append(contentsOf: ",\"id\":".utf8)
            appendJSONString(id, to: &out)
        }
        if let data = operation.data {
            out.append(contentsOf: ",\"data\":".utf8)
            guard data.appendJSON(to: &out) else {
                throw transactionInvalid("Transaction operation \(index): data holds a number that is not finite.")
            }
        }
        if let ifExists = operation.ifExists {
            out.append(contentsOf: (ifExists ? ",\"ifExists\":true" : ",\"ifExists\":false").utf8)
        }
        if let ifUpdatedAt = operation.ifUpdatedAt {
            out.append(contentsOf: ",\"ifUpdatedAt\":".utf8)
            appendJSONString(ifUpdatedAt, to: &out)
        }
        out.append(0x7D)
    }
    out.append(contentsOf: (returnDocuments ? "],\"returnDocuments\":true}" : "],\"returnDocuments\":false}").utf8)
    return Data(out)
}

private func transactionInvalid(_ message: String) -> TerraScaleError {
    TerraScaleError(kind: .invalid, code: "validation_error", message: message)
}

extension TransactionResultItem: JSONReadable {
    static func read(from reader: inout JSONReader) throws -> TransactionResultItem {
        var op: String?
        var collection: String?
        var id: String?
        var document: StoredDocument<[String: JSONValue]>?
        var missing: Bool?
        var updatedAt: String?
        try reader.object { reader, key in
            switch key {
            case "op":
                try reader.set(&op) { try $0.string() }
            case "collection":
                try reader.set(&collection) { try $0.string() }
            case "id":
                try reader.set(&id) { try $0.string() }
            case "document":
                try reader.set(&document, StoredDocument<[String: JSONValue]>.read)
            case "missing":
                try reader.set(&missing) { try $0.bool() }
            case "updatedAt":
                try reader.set(&updatedAt) { try $0.string() }
            default:
                _ = try reader.value()
            }
        }
        return TransactionResultItem(
            op: try requireField(op),
            collection: try requireField(collection),
            id: try requireField(id),
            document: document,
            missing: missing,
            updatedAt: updatedAt
        )
    }
}

extension TransactionResponse: JSONReadable {
    static func read(from reader: inout JSONReader) throws -> TransactionResponse {
        var results: [TransactionResultItem]?
        try reader.object { reader, key in
            if key == "results" {
                try reader.set(&results) { try $0.list(TransactionResultItem.read) }
            } else {
                _ = try reader.value()
            }
        }
        return TransactionResponse(results: try requireField(results))
    }
}
