import Foundation

public enum FilterOperator: String, Sendable, Equatable, Codable {
    case eq = "Eq"
    case neq = "Neq"
    case gt = "Gt"
    case gte = "Gte"
    case lt = "Lt"
    case lte = "Lte"
    case `in` = "In"
    case notIn = "NotIn"
    case contains = "Contains"
    case iContains = "IContains"
    case startsWith = "StartsWith"
    case endsWith = "EndsWith"
    case arrayContains = "ArrayContains"
    case isNull = "IsNull"
    case exists = "Exists"
    case and = "And"
    case or = "Or"
    case not = "Not"
    case relation = "Relation"
}

public final class FilterNode: Sendable, Equatable, Codable {
    public let op: FilterOperator
    public let field: String?
    public let value: JSONValue?
    public let children: [FilterNode]?
    public let relationName: String?
    public let relationFilter: FilterNode?
    public let fields: [String]?
    public let args: [Expr]?

    public init(
        op: FilterOperator,
        field: String? = nil,
        value: JSONValue? = nil,
        children: [FilterNode]? = nil,
        relationName: String? = nil,
        relationFilter: FilterNode? = nil,
        fields: [String]? = nil,
        args: [Expr]? = nil
    ) {
        self.op = op
        self.field = field
        self.value = value
        self.children = children
        self.relationName = relationName
        self.relationFilter = relationFilter
        self.fields = fields
        self.args = args
    }

    public static func == (lhs: FilterNode, rhs: FilterNode) -> Bool {
        lhs.op == rhs.op
            && lhs.field == rhs.field
            && lhs.value == rhs.value
            && lhs.children == rhs.children
            && lhs.relationName == rhs.relationName
            && lhs.relationFilter == rhs.relationFilter
            && lhs.fields == rhs.fields
            && lhs.args == rhs.args
    }

    public func toJSONValue() -> JSONValue {
        var map: [String: JSONValue] = ["op": .string(op.rawValue)]
        if let field {
            map["field"] = .string(field)
        }
        if let fields {
            map["fields"] = .array(fields.map { .string($0) })
        }
        if let value {
            map["value"] = value
        }
        if let children {
            map["children"] = .array(children.map { $0.toJSONValue() })
        }
        if let relationName {
            map["relationName"] = .string(relationName)
        }
        if let relationFilter {
            map["relationFilter"] = relationFilter.toJSONValue()
        }
        if let args {
            map["args"] = .array(args.map { $0.toJSONValue() })
        }
        return .object(map)
    }

    private enum CodingKeys: String, CodingKey {
        case op
        case field
        case value
        case children
        case relationName
        case relationFilter
        case fields
        case args
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.op = try container.decode(FilterOperator.self, forKey: .op)
        self.field = try container.decodeIfPresent(String.self, forKey: .field)
        if container.contains(.value) {
            if try container.decodeNil(forKey: .value) {
                self.value = .null
            } else {
                self.value = try container.decode(JSONValue.self, forKey: .value)
            }
        } else {
            self.value = nil
        }
        self.children = try container.decodeIfPresent([FilterNode].self, forKey: .children)
        self.relationName = try container.decodeIfPresent(String.self, forKey: .relationName)
        self.relationFilter = try container.decodeIfPresent(FilterNode.self, forKey: .relationFilter)
        self.fields = try container.decodeIfPresent([String].self, forKey: .fields)
        self.args = try container.decodeIfPresent([Expr].self, forKey: .args)
    }

    public func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        try container.encode(op, forKey: .op)
        try container.encodeIfPresent(field, forKey: .field)
        try container.encodeIfPresent(fields, forKey: .fields)
        if let value {
            try container.encode(value, forKey: .value)
        }
        try container.encodeIfPresent(children, forKey: .children)
        try container.encodeIfPresent(relationName, forKey: .relationName)
        try container.encodeIfPresent(relationFilter, forKey: .relationFilter)
        try container.encodeIfPresent(args, forKey: .args)
    }
}

public enum Filter {
    public static func eq(_ field: String, _ value: JSONValue) -> FilterNode {
        FilterNode(op: .eq, field: field, value: value)
    }

    public static func neq(_ field: String, _ value: JSONValue) -> FilterNode {
        FilterNode(op: .neq, field: field, value: value)
    }

    public static func gt(_ field: String, _ value: JSONValue) -> FilterNode {
        FilterNode(op: .gt, field: field, value: value)
    }

    public static func gte(_ field: String, _ value: JSONValue) -> FilterNode {
        FilterNode(op: .gte, field: field, value: value)
    }

    public static func lt(_ field: String, _ value: JSONValue) -> FilterNode {
        FilterNode(op: .lt, field: field, value: value)
    }

    public static func lte(_ field: String, _ value: JSONValue) -> FilterNode {
        FilterNode(op: .lte, field: field, value: value)
    }

    public static func `in`(_ field: String, _ values: [JSONValue]) -> FilterNode {
        FilterNode(op: .in, field: field, value: .array(values))
    }

    public static func notIn(_ field: String, _ values: [JSONValue]) -> FilterNode {
        FilterNode(op: .notIn, field: field, value: .array(values))
    }

    public static func inGroups(_ fields: [String], _ groups: [[JSONValue]]) -> FilterNode {
        FilterNode(op: .in, value: .array(groups.map { .array($0) }), fields: fields)
    }

    public static func notInGroups(_ fields: [String], _ groups: [[JSONValue]]) -> FilterNode {
        FilterNode(op: .notIn, value: .array(groups.map { .array($0) }), fields: fields)
    }

    public static func contains(_ field: String, _ value: String) -> FilterNode {
        FilterNode(op: .contains, field: field, value: .string(value))
    }

    public static func iContains(_ field: String, _ value: String) -> FilterNode {
        FilterNode(op: .iContains, field: field, value: .string(value))
    }

    public static func startsWith(_ field: String, _ value: String) -> FilterNode {
        FilterNode(op: .startsWith, field: field, value: .string(value))
    }

    public static func endsWith(_ field: String, _ value: String) -> FilterNode {
        FilterNode(op: .endsWith, field: field, value: .string(value))
    }

    public static func arrayContains(_ field: String, _ value: JSONValue) -> FilterNode {
        FilterNode(op: .arrayContains, field: field, value: value)
    }

    public static func isNull(_ field: String) -> FilterNode {
        FilterNode(op: .isNull, field: field)
    }

    public static func isNotNull(_ field: String) -> FilterNode {
        FilterNode(op: .isNull, field: field, value: .bool(false))
    }

    public static func exists(_ field: String, present: Bool = true) -> FilterNode {
        FilterNode(op: .exists, field: field, value: .bool(present))
    }

    public static func and(_ nodes: [FilterNode]) -> FilterNode {
        FilterNode(op: .and, children: nodes)
    }

    public static func or(_ nodes: [FilterNode]) -> FilterNode {
        FilterNode(op: .or, children: nodes)
    }

    public static func not(_ node: FilterNode) -> FilterNode {
        FilterNode(op: .not, children: [node])
    }

    public static func relation(_ name: String, where filter: FilterNode? = nil) -> FilterNode {
        FilterNode(op: .relation, relationName: name, relationFilter: filter)
    }

    public static func expression(_ op: FilterOperator, _ args: [Expr]) -> FilterNode {
        FilterNode(op: op, args: args)
    }

    public static func expression(_ condition: Expr) -> FilterNode {
        FilterNode(op: .and, args: [condition])
    }

    public static func compare(_ op: FilterOperator, _ left: Expr, _ right: Expr) -> FilterNode {
        FilterNode(op: op, args: [left, right])
    }

    public static func compareFields(_ op: FilterOperator, _ left: String, _ right: String) -> FilterNode {
        compare(op, Expr.field(left), Expr.field(right))
    }

    public static func between(_ field: String, _ low: JSONValue, _ high: JSONValue) -> FilterNode {
        between(Expr.field(field), Expr.value(low), Expr.value(high))
    }

    public static func between(_ subject: Expr, _ low: Expr, _ high: Expr) -> FilterNode {
        expression(Expr.between(subject, low, high))
    }

    public static func isEmpty(_ field: String) -> FilterNode {
        isEmpty(Expr.field(field))
    }

    public static func isEmpty(_ subject: Expr) -> FilterNode {
        expression(Expr.isEmpty(subject))
    }

    public static func isJsonNull(_ field: String) -> FilterNode {
        compare(.eq, Expr.typeOf(Expr.field(field)), Expr.value(.string("null")))
    }

    public static func isMissing(_ field: String) -> FilterNode {
        compare(.eq, Expr.typeOf(Expr.field(field)), Expr.value(.string("missing")))
    }
}

func combineFilters(_ op: FilterOperator, left: FilterNode?, right: FilterNode) -> FilterNode {
    guard let left else {
        return right
    }
    if left.op == op, let existing = left.children {
        return FilterNode(op: op, children: existing + [right])
    }
    return FilterNode(op: op, children: [left, right])
}
