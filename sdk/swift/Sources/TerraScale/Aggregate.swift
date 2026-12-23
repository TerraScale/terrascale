import Foundation

public enum AggregateFunction: String, Codable, Sendable, Equatable {
    case count = "Count"
    case sum = "Sum"
    case avg = "Avg"
    case min = "Min"
    case max = "Max"
}

public enum AggregateNumbers: String, Codable, Sendable, Equatable {
    case json = "Json"
    case text = "Text"
}

public struct AggregateMetric: Codable, Sendable, Equatable {
    public let alias: String
    public let function: AggregateFunction
    public let field: String?

    public init(_ alias: String, _ function: AggregateFunction, field: String? = nil) {
        self.alias = alias
        self.function = function
        self.field = field
    }

    private enum CodingKeys: String, CodingKey {
        case alias = "as"
        case function
        case field
    }
}

public struct AggregateOptions: Sendable, Equatable {
    public let `where`: FilterNode?
    public let groupBy: [String]?
    public let metrics: [AggregateMetric]?
    public let explain: Bool
    public let numbers: AggregateNumbers?
    public let request: RequestOptions?

    public init(
        where filter: FilterNode? = nil,
        groupBy: [String]? = nil,
        metrics: [AggregateMetric]? = nil,
        explain: Bool = false,
        numbers: AggregateNumbers? = nil,
        request: RequestOptions? = nil
    ) {
        self.where = filter
        self.groupBy = groupBy
        self.metrics = metrics
        self.explain = explain
        self.numbers = numbers
        self.request = request
    }
}

public struct AggregateExplain: Codable, Sendable, Equatable {
    public let access: String
    public let index: String?
    public let covering: Bool
    public let sortsGroups: Bool
    public let warning: String?
    public let warningMessage: String?

    public init(
        access: String,
        index: String?,
        covering: Bool,
        sortsGroups: Bool,
        warning: String?,
        warningMessage: String?
    ) {
        self.access = access
        self.index = index
        self.covering = covering
        self.sortsGroups = sortsGroups
        self.warning = warning
        self.warningMessage = warningMessage
    }
}

public struct AggregateResponse: Codable, Sendable, Equatable {
    public let rows: [[String: JSONValue]]
    public let explain: AggregateExplain?

    public init(rows: [[String: JSONValue]], explain: AggregateExplain? = nil) {
        self.rows = rows
        self.explain = explain
    }
}

struct AggregateRequest: Encodable, Sendable {
    let `where`: FilterNode?
    let groupBy: [String]?
    let metrics: [AggregateMetric]?
    let explain: Bool?
    let numbers: AggregateNumbers?

    init(options: AggregateOptions?) {
        self.where = options?.where
        self.groupBy = options?.groupBy
        self.metrics = options?.metrics
        self.explain = options?.explain == true ? true : nil
        self.numbers = options?.numbers
    }
}
