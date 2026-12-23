import XCTest
import TerraScale

final class BookmarkTests: SDKTestCase {
    private let header = "x-terrascale-bookmark"

    func testTheBookmarkOfAWriteIsSentWithTheNextRead() async throws {
        let server = try startServer { $0.method == "PUT" ? .document("a", bookmark: "n1:5:100") : .document("a") }
        let client = try TerraScaleClient(url: server.url, token: "t")
        _ = try await things(client).upsert("a", data: ["n": .int(1)])
        XCTAssertEqual(client.bookmark, "n1:5:100")
        _ = try await things(client).get("a")
        XCTAssertEqual(server.requests.map { $0.headers[header] }, [nil, "n1:5:100"])
    }

    func testTheBookmarkOfOneDatabaseIsNotSentToAnother() async throws {
        let server = try startServer { $0.method == "PUT" ? .document("a", bookmark: "n1:5:100") : .document("a") }
        let client = try TerraScaleClient(url: server.url, token: "t")
        _ = try await things(client).upsert("a", data: ["n": .int(1)])
        _ = try await things(client, database: "other").get("a")
        XCTAssertNil(server.requests[1].headers[header])
    }

    func testAnOlderBookmarkDoesNotReplaceANewerOne() async throws {
        let server = try startServer { .document("a", bookmark: $0.path.hasSuffix("/late") ? "n1:4:90" : "n1:5:100") }
        let client = try TerraScaleClient(url: server.url, token: "t")
        _ = try await things(client).upsert("a", data: ["n": .int(1)])
        _ = try await things(client).upsert("late", data: ["n": .int(1)])
        XCTAssertEqual(client.bookmark, "n1:5:100")
        _ = try await things(client).get("a")
        XCTAssertEqual(server.requests[2].headers[header], "n1:5:100")
    }

    func testARestoredBookmarkIsSentUntilItIsCleared() async throws {
        let server = try startServer { _ in .document("a") }
        let client = try TerraScaleClient(url: server.url, token: "t", bookmark: "n1:5:100")
        XCTAssertEqual(client.bookmark, "n1:5:100")
        _ = try await things(client).get("a")
        client.setBookmark("n2:6:200")
        _ = try await things(client).get("a")
        client.setBookmark(nil)
        XCTAssertNil(client.bookmark)
        _ = try await things(client).get("a")
        XCTAssertEqual(server.requests.map { $0.headers[header] }, ["n1:5:100", "n2:6:200", nil])
    }

    func testAnotherTokenStartsWithoutABookmark() async throws {
        let server = try startServer { _ in .document("a") }
        let client = try TerraScaleClient(url: server.url, token: "t", bookmark: "n1:5:100")
        XCTAssertNil(client.withToken("other").bookmark)
        client.setToken("other")
        XCTAssertNil(client.bookmark)
        _ = try await things(client).get("a")
        XCTAssertNil(server.requests[0].headers[header])
        XCTAssertEqual(server.requests[0].headers["authorization"], "Bearer other")
    }

    func testForwardingCanBeTurnedOffAndAGivenHeaderWins() async throws {
        let server = try startServer { _ in .document("a") }
        let silent = try TerraScaleClient(url: server.url, token: "t", bookmark: "n1:5:100", forwardBookmarks: false)
        _ = try await things(silent).get("a")
        let client = try TerraScaleClient(url: server.url, token: "t", bookmark: "n1:5:100")
        let own = RequestOptions(headers: ["X-TerraScale-Bookmark": "n9:1:1"])
        _ = try await things(client).get("a", options: GetDocumentOptions(request: own))
        XCTAssertEqual(server.requests.map { $0.headers[header] }, [nil, "n9:1:1"])
    }
}
