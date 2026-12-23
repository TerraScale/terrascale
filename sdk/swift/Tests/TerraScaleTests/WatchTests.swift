import Foundation
import XCTest
import TerraScale

final class WatchTests: SDKTestCase {
    private func snapshots(
        _ client: TerraScaleClient,
        until count: Int = .max,
        options: WatchOptions? = nil
    ) async throws -> Int {
        let collection = things(client)
        let watch = Task {
            var seen = 0
            for try await _ in collection.watch(options: options) {
                seen += 1
                if seen == count {
                    break
                }
            }
            return seen
        }
        let limit = Task {
            try await Task.sleep(nanoseconds: 5_000_000_000)
            watch.cancel()
        }
        defer { limit.cancel() }
        return try await watch.value
    }

    func testARefusedWatchEndsWithTheErrorOfTheServer() async throws {
        let server = try startServer { _ in .failure(401, code: "unauthorized") }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let error = try await sdkError { try await snapshots(client) }
        XCTAssertTrue(error.isUnauthorized)
        XCTAssertEqual(server.requests.count, 1)
    }

    func testAWatchConnectsAgainWhenTheStreamEnds() async throws {
        let server = try startServer { _ in
            StubResponse(
                headers: ["Content-Type": "text/event-stream"],
                body: "event: live\ndata: {\"q\":{\"watch\":{\"reset\":true,\"put\":[]}}}\n\n"
            )
        }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let seen = try await snapshots(client, until: 2, options: WatchOptions(reconnectDelay: 0.01))
        XCTAssertEqual(seen, 2)
        XCTAssertEqual(server.requests.count, 2)
    }

    func testAWatchReportsAServerThatCannotBeReached() async throws {
        let client = try TerraScaleClient(url: "http://127.0.0.1:1", token: "t")
        let error = try await sdkError { try await snapshots(client, options: WatchOptions(maxReconnectAttempts: 0)) }
        XCTAssertEqual(error.kind, .network)
    }
}
