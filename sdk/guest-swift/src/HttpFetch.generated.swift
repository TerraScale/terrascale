import FoundationEssentials

enum HttpFetch {}

struct HttpFetchFetchInput: Encodable {
    let op = "fetch"
    var url: String
    var method: String?
    var headers: [[String]]?
    var timeoutMs: Int64?
    var clientCertificate: String?
    var secretHeaders: [[String]]?
}

struct HttpFetchFetchResult: Decodable {
    var status: Int64
    var headers: [[String]]
}

extension HttpFetch {
    @discardableResult
    static func fetch(_ input: HttpFetchFetchInput, body: Data = Data()) throws -> Packet<HttpFetchFetchResult> {
        try hostCall(ts_http_fetch, input, body, as: HttpFetchFetchResult.self)
    }
}
