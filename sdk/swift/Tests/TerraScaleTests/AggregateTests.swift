import XCTest
import TerraScale

final class AggregateTests: SDKTestCase {
    private let plan = #""plan":{"access":"indexSearch","index":"by_location","covering":true,"sorted":false,"warning":null,"summary":"s"}"#

    private func exact() -> AggregateOptions {
        AggregateOptions(
            where: Filter.inGroups(["location", "variant"], [["north", "red"], ["south", "blue"]]),
            groupBy: ["location"],
            metrics: [AggregateMetric("quantity", .sum, field: "quantity")],
            explain: true,
            numbers: .text
        )
    }

    private func sales(_ server: StubServer) throws -> CollectionHandle<[String: JSONValue]> {
        try TerraScaleClient(url: server.url, token: "t").db("main").collection("sales")
    }

    func testCountSumAndAverageOfGroups() async throws {
        let server = try startServer { _ in
            StubResponse(body: #"{"rows":[{"region":"eu","n":2,"total":30,"mean":15.5},{"region":"us","n":3,"total":18,"mean":6}]}"#)
        }
        let answer = try await sales(server).aggregate(options: AggregateOptions(
            where: Filter.gt("amount", 1),
            groupBy: ["region"],
            metrics: [
                AggregateMetric("n", .count),
                AggregateMetric("total", .sum, field: "amount"),
                AggregateMetric("mean", .avg, field: "amount"),
            ]
        ))
        XCTAssertEqual(answer.rows, [
            ["region": "eu", "n": .int(2), "total": .int(30), "mean": .double(15.5)],
            ["region": "us", "n": .int(3), "total": .int(18), "mean": .int(6)],
        ])
        XCTAssertNil(answer.plan)
        let request = server.requests[0]
        XCTAssertEqual(request.method, "POST")
        XCTAssertEqual(request.path, "/databases/main/collections/sales/aggregate")
        XCTAssertEqual(Set(request.json.keys), ["where", "groupBy", "metrics"])
        XCTAssertEqual(request.json["groupBy"] as? [String], ["region"])
        XCTAssertEqual(request.json["metrics"] as? [[String: String]], [
            ["as": "n", "function": "Count"],
            ["as": "total", "function": "Sum", "field": "amount"],
            ["as": "mean", "function": "Avg", "field": "amount"],
        ])
    }

    func testAnExactExplainedAggregateSendsItsGroupsAndReadsTextAndPlan() async throws {
        let body = #"{"rows":[{"location":"north","quantity":"9007199254740995"}],"numbers":"Text",\#(plan)}"#
        let server = try startServer { _ in StubResponse(body: body) }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let answer = try await things(client).aggregate(options: exact())
        XCTAssertEqual(answer.rows.first?["quantity"], .string("9007199254740995"))
        XCTAssertEqual(answer.numbers, .text)
        XCTAssertEqual(answer.plan?.index, "by_location")
        let sent = try XCTUnwrap(server.requests.first)
        XCTAssertEqual(sent.path, "/databases/main/collections/things/aggregate")
        let filter = try XCTUnwrap(sent.json["where"] as? [String: Any])
        XCTAssertEqual(filter["op"] as? String, "In")
        XCTAssertEqual(filter["fields"] as? [String], ["location", "variant"])
        XCTAssertEqual(filter["value"] as? [[String]], [["north", "red"], ["south", "blue"]])
        XCTAssertEqual(sent.json["explain"] as? Bool, true)
        XCTAssertEqual(sent.json["numbers"] as? String, "Text")
    }

    func testAnAnswerFromAServerThatIgnoredTheOptionsIsRefused() async throws {
        let server = try startServer { _ in StubResponse(body: #"{"rows":[{"quantity":9007199254740996}]}"#) }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let numbers = try await sdkError {
            try await things(client).aggregate(options: AggregateOptions(numbers: .text))
        }
        XCTAssertEqual(numbers.kind, .parse)
        XCTAssertEqual(numbers.code, "aggregate_option_ignored")
        let explain = try await sdkError {
            try await things(client).aggregate(options: AggregateOptions(explain: true))
        }
        XCTAssertEqual(explain.code, "aggregate_option_ignored")
        let plain = try await things(client).aggregate()
        XCTAssertEqual(plain.rows.count, 1)
        XCTAssertNil(plain.plan)
        XCTAssertTrue(server.requests[2].json.isEmpty)
    }

    func testAnUnknownNumbersValueDoesNotFailTheAnswer() async throws {
        let server = try startServer { _ in StubResponse(body: #"{"rows":[{"n":1}],"numbers":"Decimal"}"#) }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let answer = try await things(client).aggregate()
        XCTAssertNil(answer.numbers)
        XCTAssertEqual(answer.rows.count, 1)
        let refused = try await sdkError {
            try await things(client).aggregate(options: AggregateOptions(numbers: .text))
        }
        XCTAssertEqual(refused.code, "aggregate_option_ignored")
    }

    func testARefusedAggregateKeepsItsCode() async throws {
        let server = try startServer { _ in .failure(400, code: "validation_error") }
        let collection = try sales(server)
        let error = try await sdkError { try await collection.aggregate(options: AggregateOptions(metrics: [AggregateMetric("x", .sum)])) }
        XCTAssertTrue(error.isValidation)
        XCTAssertEqual(error.code, "validation_error")
    }
}
