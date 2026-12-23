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

public struct QueryPlan: Codable, Sendable, Equatable {
    public let access: String
    public let index: String?
    public let covering: Bool
    public let sorted: Bool
    public let warning: String?
    public let summary: String

    public init(
        access: String,
        index: String?,
        covering: Bool,
        sorted: Bool,
        warning: String?,
        summary: String
    ) {
        self.access = access
        self.index = index
        self.covering = covering
        self.sorted = sorted
        self.warning = warning
        self.summary = summary
    }
}

public struct AggregateResponse: Codable, Sendable, Equatable {
    public let rows: [[String: JSONValue]]
    public let numbers: AggregateNumbers?
    public let plan: QueryPlan?

    public init(rows: [[String: JSONValue]], numbers: AggregateNumbers? = nil, plan: QueryPlan? = nil) {
        self.rows = rows
        self.numbers = numbers
        self.plan = plan
    }

    private enum CodingKeys: String, CodingKey {
        case rows
        case numbers
        case plan
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        rows = try container.decode([[String: JSONValue]].self, forKey: .rows)
        let raw = try? container.decodeIfPresent(String.self, forKey: .numbers)
        numbers = raw.flatMap { $0 }.flatMap(AggregateNumbers.init(rawValue:))
        plan = try container.decodeIfPresent(QueryPlan.self, forKey: .plan)
    }
}

let aggregateNumbersIgnored = "The server ignored numbers: Text, so whole results could be rounded. Every server must run a version that supports it."
let aggregateExplainIgnored = "The server ignored explain: true. Every server must run a version that supports it."

func checkAggregateAnswer(_ options: AggregateOptions?, _ answer: AggregateResponse) throws -> AggregateResponse {
    if options?.numbers == .text && answer.numbers != .text {
        throw TerraScaleError(kind: .parse, code: "aggregate_option_ignored", message: aggregateNumbersIgnored)
    }
    if options?.explain == true && answer.plan == nil {
        throw TerraScaleError(kind: .parse, code: "aggregate_option_ignored", message: aggregateExplainIgnored)
    }
    return answer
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
