import FoundationEssentials

enum Crypto {}

struct CryptoSignXmlInput: Encodable {
    let op = "signXml"
    var certificate: String
    var referenceId: String
    var algorithm: String
}

struct CryptoSignXmlResult: Decodable {
    var certificateNotAfter: String
}

extension Crypto {
    @discardableResult
    static func signXml(_ input: CryptoSignXmlInput, body: Data = Data()) throws -> Packet<CryptoSignXmlResult> {
        try hostCall(ts_crypto, input, body, as: CryptoSignXmlResult.self)
    }
}

struct CryptoSignInput: Encodable {
    let op = "sign"
    var key: String
    var algorithm: String
}

struct CryptoSignResult: Decodable {

}

extension Crypto {
    @discardableResult
    static func sign(_ input: CryptoSignInput, body: Data = Data()) throws -> Packet<CryptoSignResult> {
        try hostCall(ts_crypto, input, body, as: CryptoSignResult.self)
    }
}

struct CryptoVerifyInput: Encodable {
    let op = "verify"
    var key: String
    var algorithm: String
    var signature: String
}

struct CryptoVerifyResult: Decodable {
    var valid: Bool
}

extension Crypto {
    @discardableResult
    static func verify(_ input: CryptoVerifyInput, body: Data = Data()) throws -> CryptoVerifyResult {
        try hostCall(ts_crypto, input, body, as: CryptoVerifyResult.self).meta
    }
}

struct CryptoCertificateInput: Encodable {
    let op = "certificate"
    var certificate: String
}

struct CryptoCertificateResult: Decodable {
    var subject: String
    var issuer: String
    var serialNumber: String
    var notBefore: String
    var notAfter: String
}

extension Crypto {
    @discardableResult
    static func certificate(_ input: CryptoCertificateInput) throws -> CryptoCertificateResult {
        try hostCall(ts_crypto, input, as: CryptoCertificateResult.self).meta
    }
}

struct CryptoHashInput: Encodable {
    let op = "hash"
    var algorithm: String
}

typealias CryptoHashResult = CryptoSignResult

extension Crypto {
    @discardableResult
    static func hash(_ input: CryptoHashInput, body: Data = Data()) throws -> Packet<CryptoHashResult> {
        try hostCall(ts_crypto, input, body, as: CryptoHashResult.self)
    }
}

struct CryptoHmacInput: Encodable {
    let op = "hmac"
    var secret: String
    var algorithm: String
}

typealias CryptoHmacResult = CryptoSignResult

extension Crypto {
    @discardableResult
    static func hmac(_ input: CryptoHmacInput, body: Data = Data()) throws -> Packet<CryptoHmacResult> {
        try hostCall(ts_crypto, input, body, as: CryptoHmacResult.self)
    }
}

struct CryptoRandomInput: Encodable {
    let op = "random"
    var bytes: Int64
}

typealias CryptoRandomResult = CryptoSignResult

extension Crypto {
    @discardableResult
    static func random(_ input: CryptoRandomInput) throws -> Packet<CryptoRandomResult> {
        try hostCall(ts_crypto, input, as: CryptoRandomResult.self)
    }
}
