import FoundationEssentials

enum AppCall {}

struct AppCallCallInput: Encodable {
    let op = "call"
    var app: String
    var export: String
    var payload: JSONValue?
}

struct AppCallCallResult: Decodable {
    var result: JSONValue
}

extension AppCall {
    @discardableResult
    static func call(_ input: AppCallCallInput, body: Data = Data()) throws -> Packet<AppCallCallResult> {
        try hostCall(ts_app_call, input, body, as: AppCallCallResult.self)
    }
}

struct AppCallRegistryInput: Encodable {
    let op = "registry"
}

struct AppCallRegistryResultAppsItem: Decodable {
    var app: String
    var mount: String
    var version: String
    var menu: [[String: JSONValue]]
    var permissions: [[String: JSONValue]]
    var tools: [[String: JSONValue]]
    var untrusted: Bool
}

struct AppCallRegistryResult: Decodable {
    var apps: [AppCallRegistryResultAppsItem]
    var untrusted: Bool
    var permissionsNote: String
    var trustNote: String
}

extension AppCall {
    @discardableResult
    static func registry(_ input: AppCallRegistryInput = .init()) throws -> AppCallRegistryResult {
        try hostCall(ts_app_call, input, as: AppCallRegistryResult.self).meta
    }
}
