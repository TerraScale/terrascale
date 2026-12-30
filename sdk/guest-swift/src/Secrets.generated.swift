import FoundationEssentials

enum Secrets {}

struct SecretsGetInput: Encodable {
    let op = "get"
    var name: String
}

struct SecretsGetResult: Decodable {
    var value: String
}

extension Secrets {
    @discardableResult
    static func get(_ input: SecretsGetInput) throws -> SecretsGetResult {
        try hostCall(ts_secrets, input, as: SecretsGetResult.self).meta
    }
}
