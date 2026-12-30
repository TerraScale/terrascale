import XCTest
import TerraScale

final class ErrorTests: SDKTestCase {
    func testAnHTTPErrorKeepsItsCodeMessageAndRequestID() async throws {
        let server = try startServer { _ in
            .failure(404, code: "document_not_found", headers: ["X-Request-Id": "r1", "X-TerraScale-Region": "fra"])
        }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let error = try await sdkError { try await things(client).get("a") }
        XCTAssertEqual(error.kind, .http)
        XCTAssertEqual(error.status, 404)
        XCTAssertEqual(error.code, "document_not_found")
        XCTAssertEqual(error.message, "stub document_not_found")
        XCTAssertEqual(error.requestId, "r1")
        XCTAssertEqual(error.region, "fra")
        XCTAssertTrue(error.isNotFound)
        XCTAssertFalse(error.isRetryable)
        XCTAssertEqual(server.requests.count, 1)
    }

    func testAReadIsRepeatedWhenTheServerIsUnavailable() async throws {
        let server = try startServer { _ in .failure(503, code: "busy", headers: ["Retry-After": "0"]) }
        let client = try TerraScaleClient(url: server.url, token: "t", maxAttempts: 3)
        let error = try await sdkError { try await things(client).get("a") }
        XCTAssertEqual(error.code, "busy")
        XCTAssertTrue(error.isRetryable)
        XCTAssertEqual(server.requests.count, 3)
    }

    func testAQueueSendIsRepeatedOnlyWhenNothingWasStored() async throws {
        for (code, want) in [("queue_moving", 3), ("queue_owner_unavailable", 1)] {
            let server = try startServer { _ in .failure(503, code: code, headers: ["Retry-After": "0"]) }
            let client = try TerraScaleClient(url: server.url, token: "t", maxAttempts: 3)
            let error = try await sdkError { try await client.db("main").queue("jobs", as: [String: Int].self).send(["n": 1]) }
            XCTAssertEqual(error.outcomeUnknown, want == 1)
            XCTAssertEqual(server.requests.count, want)
        }
    }

    func testAnInsertIsRepeatedOnlyWhenNothingWasWritten() async throws {
        for (code, want) in [("strong_owner_unavailable", 3), ("strong_outcome_unknown", 1)] {
            let server = try startServer { _ in .failure(503, code: code, headers: ["Retry-After": "0"]) }
            let client = try TerraScaleClient(url: server.url, token: "t", maxAttempts: 3)
            let error = try await sdkError { try await things(client).insert(["n": .int(1)]) }
            XCTAssertEqual(error.outcomeUnknown, want == 1)
            XCTAssertEqual(server.requests.count, want)
        }
    }

    func testAnInsertWithoutAnAnswerIsNotRepeated() async throws {
        let server = try startServer { _ in .failure(502, code: "bad_gateway", headers: ["Retry-After": "0"]) }
        let client = try TerraScaleClient(url: server.url, token: "t", maxAttempts: 3)
        let error = try await sdkError { try await things(client).insert(["n": .int(1)]) }
        XCTAssertTrue(error.outcomeUnknown)
        XCTAssertFalse(error.isRetryable)
        XCTAssertEqual(server.requests.count, 1)
    }

    func testALongRetryAfterEndsTheCall() async throws {
        let server = try startServer { _ in .failure(429, code: "rate_limited", headers: ["Retry-After": "60"]) }
        let client = try TerraScaleClient(url: server.url, token: "t", maxAttempts: 3)
        let error = try await sdkError { try await things(client).get("a") }
        XCTAssertTrue(error.isRateLimited)
        XCTAssertEqual(error.retryAfterSeconds, 60)
        XCTAssertEqual(server.requests.count, 1)
    }

    func testAChangedDocumentFailsTheCondition() async throws {
        let server = try startServer { _ in .failure(412, code: "precondition_failed") }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let condition = WriteConditionOptions(expectedUpdatedAt: "2026-01-01T00:00:00Z")
        let error = try await sdkError { try await things(client).upsert("a", data: ["n": .int(1)], options: condition) }
        XCTAssertTrue(error.isPreconditionFailed)
        XCTAssertTrue(server.requests[0].path.contains("expectedUpdatedAt="))
    }

    func testAPageFromAProxyAndABrokenAnswerAreReported() async throws {
        let server = try startServer { request in
            request.path.hasSuffix("/html")
                ? StubResponse(status: 500, headers: ["Content-Type": "text/html"], body: "<html><title>Oops</title></html>")
                : StubResponse(body: "not json")
        }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let page = try await sdkError { try await things(client).get("html") }
        XCTAssertEqual(page.code, "server_error")
        XCTAssertTrue(page.message.contains("Oops"))
        let broken = try await sdkError { try await things(client).get("broken") }
        XCTAssertEqual(broken.kind, .parse)
    }

    func testASlowServerAndAClosedPortAreReported() async throws {
        let server = try startServer { _ in StubResponse(delay: 5) }
        let slow = try TerraScaleClient(url: server.url, token: "t", timeout: 2, maxAttempts: 1)
        let start = Date()
        let late = try await sdkError { try await things(slow).get("a") }
        XCTAssertEqual(late.kind, .timeout)
        XCTAssertGreaterThan(Date().timeIntervalSince(start), 0.8)
        let gone = try StubServer { _ in StubResponse() }
        gone.stop()
        let closed = try TerraScaleClient(url: gone.url, token: "t", maxAttempts: 1)
        let refused = try await sdkError { try await things(closed).get("a") }
        XCTAssertEqual(refused.kind, .network)
    }

    func testAnEmptyTokenIsNotSent() async throws {
        let server = try startServer { _ in .document("a") }
        let client = try TerraScaleClient(url: server.url, token: "t").withToken("")
        let error = try await sdkError { try await things(client).get("a") }
        XCTAssertEqual(error.code, "empty_token")
        XCTAssertEqual(server.requests.count, 0)
    }
}
