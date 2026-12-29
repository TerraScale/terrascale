import FoundationEssentials

struct LiveWatch: Encodable {
    var collection: String
    var database: String?
    var `where`: Filter?
}

extension Response {
    static func live(watch: [LiveWatch] = [], room: String? = nil, state: JSONValue? = nil, signals: JSONValue? = nil, html: String? = nil, selector: String? = nil, share: String? = nil) throws -> Self {
        var d: [String: JSONValue] = ["kind": .string("live"), "render": .string("render")]
        if !watch.isEmpty { d["watch"] = try .encode(watch) }
        d["room"] = room.map(JSONValue.string)
        d["state"] = state
        d["signals"] = signals
        d["html"] = html.map(JSONValue.string)
        d["selector"] = selector.map(JSONValue.string)
        d["share"] = share.map(JSONValue.string)
        return Packet(meta: .init(status: 200, directive: d))
    }

    static func proxy(url: String, method: String = "POST", headers: [[String]] = [], secretHeaders: [[String]] = [], transform: Bool = false, body: Data = Data()) throws -> Self {
        var d: [String: JSONValue] = ["kind": .string("proxy"), "url": .string(url), "method": .string(method)]
        d["headers"] = try .encode(headers)
        d["secretHeaders"] = try .encode(secretHeaders)
        if transform { d["transform"] = .string("transform") }
        return Packet(meta: .init(status: 200, directive: d), body: body)
    }

    static func socket(rooms: [String], state: JSONValue? = nil, subprotocol: String? = nil) -> Self {
        var d: [String: JSONValue] = ["kind": .string("socket"), "room": .array(rooms.map(JSONValue.string))]
        d["state"] = state
        d["subprotocol"] = subprotocol.map(JSONValue.string)
        return Packet(meta: .init(status: 200, directive: d))
    }
}

struct SocketAction: Encodable {
    enum Kind: String, Encodable { case send, broadcast, join, leave, close }
    let type: Kind
    var connection: String?
    var room: String?
    var exceptSelf: Bool?
    var data: String?
    var dataIndex: Int?
    var code: Int?
    var reason: String?
}

struct LiveEvent: Encodable {
    enum Kind: String, Encodable { case elements, signals, event, redirect, close }
    let type: Kind
    var html: String?
    var selector: String?
    var mode: String?
    var signals: JSONValue?
    var name: String?
    var data: JSONValue?
    var url: String?
}

struct LocalizedText: Encodable {
    let en: String
    let ptBR: String
    enum CodingKeys: String, CodingKey { case en, ptBR = "pt-BR" }
}

struct MenuItem: Encodable {
    let id: String
    let path: String
    var icon: String?
    var order: Int?
    let label: LocalizedText
    var permission: String?
}

struct Permission: Encodable {
    let id: String
    let label: LocalizedText
}

struct Tool: Encodable {
    let name: String
    let export: String
    let description: LocalizedText
    let input: JSONValue
    var permission: String?
}

extension DescribeManifestOutput {
    static func describe(menu: [MenuItem] = [], permissions: [Permission] = [], tools: [Tool] = []) throws -> Self {
        try Self(menu: menu.map(object), permissions: permissions.map(object), tools: tools.map(object))
    }
}

extension RenderOutput {
    static func send(_ events: [LiveEvent], state: JSONValue? = nil) throws -> Self {
        try Self(events: events.map(object), state: state)
    }
}

extension OnWsMessageOutput {
    static func send(_ actions: [SocketAction], state: JSONValue? = nil, parts: [Int64]? = nil) throws -> Self {
        try Self(actions: actions.map(object), state: state, parts: parts)
    }
}
