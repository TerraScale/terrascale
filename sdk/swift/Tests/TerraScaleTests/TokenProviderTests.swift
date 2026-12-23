import XCTest
import TerraScale

private actor Calls {
    private(set) var refreshes: [Bool] = []

    func add(_ refresh: Bool) {
        refreshes.append(refresh)
    }
}

final class TokenProviderTests: SDKTestCase {
    func testARefusedTokenIsRefreshedOnce() async throws {
        let server = try startServer {
            $0.headers["authorization"] == "Bearer new" ? .document("a") : .failure(401, code: "unauthorized")
        }
        let calls = Calls()
        let client = try TerraScaleClient(url: server.url, tokenProvider: { request in
            await calls.add(request.refresh)
            return request.refresh ? "new" : "old"
        })
        let document = try await things(client).get("a")
        XCTAssertEqual(document.id, "a")
        XCTAssertEqual(server.requests.map { $0.headers["authorization"] }, ["Bearer old", "Bearer new"])
        let refreshes = await calls.refreshes
        XCTAssertEqual(refreshes, [false, true])
    }

    func testATokenThatStaysRefusedEndsTheCall() async throws {
        let server = try startServer { _ in .failure(401, code: "unauthorized") }
        let client = try TerraScaleClient(url: server.url, tokenProvider: { $0.refresh ? "new" : "old" })
        let error = try await sdkError { try await things(client).get("a") }
        XCTAssertTrue(error.isUnauthorized)
        XCTAssertEqual(server.requests.count, 2)
    }

    func testCallsAtTheSameTimeShareOneTokenRequest() async throws {
        let server = try startServer { _ in .document("a") }
        let calls = Calls()
        let client = try TerraScaleClient(url: server.url, tokenProvider: { request in
            await calls.add(request.refresh)
            try await Task.sleep(nanoseconds: 1_000_000_000)
            return "shared"
        })
        let collection = things(client)
        try await withThrowingTaskGroup(of: Void.self) { group in
            for _ in 0..<5 {
                group.addTask { _ = try await collection.get("a") }
            }
            try await group.waitForAll()
        }
        let refreshes = await calls.refreshes
        XCTAssertEqual(refreshes, [false])
        XCTAssertEqual(server.requests.count, 5)
    }

    func testAFailingProviderIsReportedAsAMissingToken() async throws {
        struct Offline: Error {}
        let server = try startServer { _ in .document("a") }
        let client = try TerraScaleClient(url: server.url, tokenProvider: { _ in throw Offline() }, maxAttempts: 1)
        let error = try await sdkError { try await things(client).get("a") }
        XCTAssertEqual(error.code, "token_unavailable")
        XCTAssertEqual(server.requests.count, 0)
    }
}
