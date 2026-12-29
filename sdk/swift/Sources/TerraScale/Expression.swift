import Foundation

public enum ExprValueType: String, Sendable, Equatable, Codable {
    case text = "Text"
    case whole = "Whole"
    case real = "Real"
    case bool = "Bool"
    case dateTime = "DateTime"
}

public enum ExprTimeUnit: String, Sendable, Equatable, Codable {
    case second
    case minute
    case hour
    case day
    case week
    case month
    case year
}

public struct Expr: Sendable, Equatable, Codable {
    private let node: JSONValue

    init(node: JSONValue) {
        self.node = node
    }

    public init(from decoder: Decoder) throws {
        self.node = try JSONValue(from: decoder)
    }

    public func encode(to encoder: Encoder) throws {
        try node.encode(to: encoder)
    }

    public func toJSONValue() -> JSONValue {
        node
    }

    func appendCanonicalJSON(to out: inout [UInt8]) -> Bool {
        node.appendCanonicalJSON(to: &out)
    }

    public static func field(_ path: String) -> Expr {
        Expr(node: .object(["field": .string(path)]))
    }

    public static func value(_ value: JSONValue, type: ExprValueType? = nil) -> Expr {
        var map: [String: JSONValue] = ["value": value]
        if let type {
            map["type"] = .string(type.rawValue)
        } else if case .double = value {
            map["type"] = .string(ExprValueType.real.rawValue)
        }
        return Expr(node: .object(map))
    }

    public static func date(_ value: Date) -> Expr {
        Expr.value(.date(value), type: .dateTime)
    }

    public static func call(_ op: String, _ args: [Expr]) -> Expr {
        Expr(node: .object(["op": .string(op), "args": .array(args.map { $0.node })]))
    }

    public static func condition(_ op: FilterOperator, _ args: [Expr]) -> Expr {
        call(op.rawValue, args)
    }

    public static func condition(_ filter: FilterNode) -> Expr {
        Expr(node: filter.toJSONValue())
    }

    public static func between(_ subject: Expr, _ low: Expr, _ high: Expr) -> Expr {
        call("Between", [subject, low, high])
    }

    public static func isEmpty(_ subject: Expr) -> Expr {
        call("IsEmpty", [subject])
    }

    public static func add(_ args: Expr...) -> Expr {
        call("Add", args)
    }

    public static func sub(_ left: Expr, _ right: Expr) -> Expr {
        call("Sub", [left, right])
    }

    public static func mul(_ args: Expr...) -> Expr {
        call("Mul", args)
    }

    public static func div(_ left: Expr, _ right: Expr) -> Expr {
        call("Div", [left, right])
    }

    public static func intDiv(_ left: Expr, _ right: Expr) -> Expr {
        call("IntDiv", [left, right])
    }

    public static func mod(_ left: Expr, _ right: Expr) -> Expr {
        call("Mod", [left, right])
    }

    public static func neg(_ arg: Expr) -> Expr {
        call("Neg", [arg])
    }

    public static func abs(_ arg: Expr) -> Expr {
        call("Abs", [arg])
    }

    public static func round(_ arg: Expr, digits: Int? = nil) -> Expr {
        guard let digits else {
            return call("Round", [arg])
        }
        return call("Round", [arg, value(.int(Int64(digits)))])
    }

    public static func floor(_ arg: Expr) -> Expr {
        call("Floor", [arg])
    }

    public static func ceil(_ arg: Expr) -> Expr {
        call("Ceil", [arg])
    }

    public static func least(_ args: Expr...) -> Expr {
        call("Least", args)
    }

    public static func greatest(_ args: Expr...) -> Expr {
        call("Greatest", args)
    }

    public static func `if`(_ condition: Expr, then: Expr, else otherwise: Expr) -> Expr {
        call("If", [condition, then, otherwise])
    }

    public static func coalesce(_ args: Expr...) -> Expr {
        call("Coalesce", args)
    }

    public static func concat(_ args: Expr...) -> Expr {
        call("Concat", args)
    }

    public static func length(_ arg: Expr) -> Expr {
        call("Length", [arg])
    }

    public static func substring(_ text: Expr, start: Expr, length: Expr? = nil) -> Expr {
        guard let length else {
            return call("Substring", [text, start])
        }
        return call("Substring", [text, start, length])
    }

    public static func trim(_ arg: Expr) -> Expr {
        call("Trim", [arg])
    }

    public static func year(_ dateTime: Expr, zone: String? = nil) -> Expr {
        zoned("Year", [dateTime], zone)
    }

    public static func month(_ dateTime: Expr, zone: String? = nil) -> Expr {
        zoned("Month", [dateTime], zone)
    }

    public static func day(_ dateTime: Expr, zone: String? = nil) -> Expr {
        zoned("Day", [dateTime], zone)
    }

    public static func hour(_ dateTime: Expr, zone: String? = nil) -> Expr {
        zoned("Hour", [dateTime], zone)
    }

    public static func minute(_ dateTime: Expr, zone: String? = nil) -> Expr {
        zoned("Minute", [dateTime], zone)
    }

    public static func weekday(_ dateTime: Expr, zone: String? = nil) -> Expr {
        zoned("Weekday", [dateTime], zone)
    }

    public static func dateTrunc(_ dateTime: Expr, unit: ExprTimeUnit, zone: String? = nil) -> Expr {
        zoned("DateTrunc", [dateTime, value(.string(unit.rawValue))], zone)
    }

    public static func dateAdd(_ dateTime: Expr, amount: Expr, unit: ExprTimeUnit) -> Expr {
        call("DateAdd", [dateTime, amount, value(.string(unit.rawValue))])
    }

    public static func dateDiff(from start: Expr, to end: Expr, unit: ExprTimeUnit) -> Expr {
        call("DateDiff", [start, end, value(.string(unit.rawValue))])
    }

    public static func now() -> Expr {
        call("Now", [])
    }

    public static func size(_ arg: Expr) -> Expr {
        call("Size", [arg])
    }

    public static func typeOf(_ arg: Expr) -> Expr {
        call("TypeOf", [arg])
    }

    private static func zoned(_ op: String, _ args: [Expr], _ zone: String?) -> Expr {
        guard let zone else {
            return call(op, args)
        }
        return call(op, args + [value(.string(zone))])
    }
}

public struct ComputedField: Sendable, Equatable, Codable {
    public let `as`: String
    public let expr: Expr

    public init(as alias: String, expr: Expr) {
        self.as = alias
        self.expr = expr
    }

    func toJSONValue() -> JSONValue {
        .object(["as": .string(self.as), "expr": expr.toJSONValue()])
    }
}
