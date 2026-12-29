import FoundationEssentials

enum Auth {}

struct AuthSessionInput: Encodable {
    let op = "session"
}

struct AuthSessionResultUser: Decodable {
    var id: String
    var email: String?
}

struct AuthSessionResultTenant: Decodable {
    var id: String
    var externalId: String
    var slug: String?
}

struct AuthSessionResult: Decodable {
    var user: AuthSessionResultUser?
    var tenant: AuthSessionResultTenant?
}

extension Auth {
    @discardableResult
    static func session(_ input: AuthSessionInput = .init()) throws -> AuthSessionResult {
        try hostCall(ts_auth, input, as: AuthSessionResult.self).meta
    }
}

struct AuthFeatureInput: Encodable {
    let op = "feature"
    var key: String
}

struct AuthFeatureResult: Decodable {
    var enabled: Bool
}

extension Auth {
    @discardableResult
    static func feature(_ input: AuthFeatureInput) throws -> AuthFeatureResult {
        try hostCall(ts_auth, input, as: AuthFeatureResult.self).meta
    }
}
