import XCTest
import TerraScale

final class TransactionTests: SDKTestCase {
    private let version = "2026-12-30T11:00:00.1234567Z"

    func testACheckAndTheConditionsAreSentAsGivenAndTheAnswerIsRead() async throws {
        let answer = """
        {"results":[
        {"op":"Check","collection":"rules","id":"tax","document":null,"later":[1]},
        {"op":"Update","collection":"orders","id":"o1","updatedAt":"\(version)"},
        {"op":"Delete","collection":"orders","id":"o2","missing":true}
        ]}
        """
        let server = try startServer { _ in StubResponse(body: answer) }
        let result = try await TerraScaleClient(url: server.url, token: "t").db("main").transaction([
            .check(collection: "rules", id: "tax", ifUpdatedAt: version),
            TransactionOperation(op: .update, collection: "orders", id: "o1", data: ["note": "a \"b\"\n\u{1}/é", "n": 1.5, "whole": 2.0], ifUpdatedAt: version),
            TransactionOperation(op: .delete, collection: "orders", id: "o2", ifExists: true, ifUpdatedAt: version),
        ], returnDocuments: false)

        let sent = try XCTUnwrap(server.requests.first)
        XCTAssertEqual(sent.path, "/databases/main/transactions")
        XCTAssertEqual(try JSONDecoder().decode(JSONValue.self, from: sent.body), [
            "operations": [
                ["op": "Check", "collection": "rules", "id": "tax", "ifUpdatedAt": .string(version)],
                [
                    "op": "Update", "collection": "orders", "id": "o1", "ifUpdatedAt": .string(version),
                    "data": ["note": "a \"b\"\n\u{1}/é", "n": 1.5, "whole": 2],
                ],
                ["op": "Delete", "collection": "orders", "id": "o2", "ifExists": true, "ifUpdatedAt": .string(version)],
            ],
            "returnDocuments": false,
        ])
        XCTAssertEqual(result.results.map(\.op), ["Check", "Update", "Delete"])
        XCTAssertNil(result.results[0].document)
        XCTAssertNil(result.results[0].updatedAt)
        XCTAssertEqual(result.results[1].updatedAt, version)
        XCTAssertEqual(result.results[2].missing, true)
    }

    func testAStaleCheckNamesItsOperation() async throws {
        let server = try startServer { _ in
            StubResponse(status: 412, body: #"{"code":"precondition_failed","message":"m","operation":{"index":1,"collection":"rules","id":"tax"}}"#)
        }
        let db = try TerraScaleClient(url: server.url, token: "t").db("main")
        let error = try await sdkError {
            try await db.transaction([.enqueue(queue: "q", body: 1), .check(collection: "rules", id: "tax", ifUpdatedAt: version)])
        }
        XCTAssertTrue(error.isPreconditionFailed)
        XCTAssertEqual(error.operation, ErrorOperation(index: 1, collection: "rules", id: "tax"))
        XCTAssertEqual(server.requests.count, 1)
    }

    func testAnUnusableOperationIsRefusedBeforeItIsSent() async throws {
        let server = try startServer { _ in StubResponse(body: #"{"results":[]}"#) }
        let db = try TerraScaleClient(url: server.url, token: "t").db("main")
        let refused: [[TransactionOperation]] = [
            [],
            [.check(collection: "rules", id: "", ifUpdatedAt: version)],
            [.check(collection: "rules", id: "tax", ifUpdatedAt: " ")],
            [TransactionOperation(op: .check, collection: "rules", id: "tax")],
            [TransactionOperation(op: .create, collection: "rules", data: ["n": .double(.nan)])],
        ]
        for operations in refused {
            let error = try await sdkError { try await db.transaction(operations) }
            XCTAssertEqual(error.kind, .invalid)
            XCTAssertEqual(error.code, "validation_error")
        }
        XCTAssertTrue(server.requests.isEmpty)
    }

    func testAnAnswerIsReadAsTheStandardDecoderReadsIt() async throws {
        let bodies = [
            #"{"a":"\u00e9\ud83d\ude00\/\t\\","b":"é😀","c":[],"d":{},"e":[[1,-2],{"x":null}],"f":true,"g":false}"#,
            #"{"a":1.0,"b":1e2,"c":-0,"d":0.1,"e":-12.75e-3,"f":9223372036854775807,"g":-9223372036854775808,"h":18446744073709551615,"i":1e300}"#,
            #" { "a" : [ 1 , 2.5 ] , "b" : "" } "#,
        ]
        for data in bodies {
            let body = #"{"later":{"n":[1]},"id":"x","createdAt":"\#(version)","updatedAt":"\#(version)","data":\#(data)}"#
            let server = try startServer { _ in StubResponse(body: body) }
            let read = try await things(TerraScaleClient(url: server.url, token: "t")).get("x")
            XCTAssertEqual(read, try JSONDecoder().decode(StoredDocument<[String: JSONValue]>.self, from: Data(body.utf8)))
            XCTAssertEqual(read.updatedAt, version)
        }
        for body in [#"{"id":"x"}"#, #"{"id":"x","createdAt":"c","updatedAt":"u","data":{"n":01}}"#, #"{"id":"x","createdAt":"c","updatedAt":"u","data":{}} x"#] {
            let server = try startServer { _ in StubResponse(body: body) }
            let error = try await sdkError { try await things(TerraScaleClient(url: server.url, token: "t")).get("x") }
            XCTAssertEqual(error.kind, .parse)
            XCTAssertEqual(error.code, "invalid_json")
        }
    }
}
