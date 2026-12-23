import Foundation
import XCTest
import TerraScale

private actor Account {
    private var token: String?

    init(_ token: String?) {
        self.token = token
    }

    func change(to token: String?) {
        self.token = token
    }

    func current() -> String? {
        token
    }
}

final class ReadTokenTests: SDKTestCase {
    @Sendable private static func readToken(for bearer: String) -> String {
        let payload = Data(#"{"p":"p1","s":"read","exp":4102444800}"#.utf8).base64EncodedString()
            .replacingOccurrences(of: "=", with: "")
        return "v0.\(payload).\(bearer)"
    }

    @Sendable private static func answer(_ request: StubRequest) -> StubResponse {
        var response = StubResponse.document("a")
        let bearer = request.headers["authorization"]?.replacingOccurrences(of: "Bearer ", with: "") ?? ""
        if !bearer.isEmpty, !bearer.hasPrefix("v0.") {
            response.headers["X-TerraScale-Read-Token"] = readToken(for: bearer)
        }
        return response
    }

    private func bearers(_ server: StubServer) -> [String?] {
        server.requests.map { $0.headers["authorization"] }
    }

    func testTheReadTokenIsReusedForTheSameAccount() async throws {
        let server = try startServer(Self.answer)
        let client = try TerraScaleClient(url: server.url, tokenProvider: { _ in "ana" })
        _ = try await things(client).get("a")
        _ = try await things(client).get("a")
        XCTAssertEqual(bearers(server), ["Bearer ana", "Bearer \(Self.readToken(for: "ana"))"])
        XCTAssertEqual(server.requests[1].path, "/projects/p1/databases/main/collections/things/documents/a")
    }

    func testTheReadTokenOfOneAccountIsNotUsedForTheNext() async throws {
        let server = try startServer(Self.answer)
        let account = Account("ana")
        let client = try TerraScaleClient(url: server.url, tokenProvider: { _ in await account.current() })
        let scoped = client.db("main", projectId: "p1").collection("things")
        _ = try await things(client).get("a")
        _ = try await scoped.get("a")
        await account.change(to: "bob")
        _ = try await things(client).get("a")
        _ = try await scoped.get("a")
        XCTAssertEqual(bearers(server), [
            "Bearer ana",
            "Bearer \(Self.readToken(for: "ana"))",
            "Bearer bob",
            "Bearer \(Self.readToken(for: "bob"))",
        ])
    }

    func testTheReadTokenIsNotUsedAfterSignOut() async throws {
        let server = try startServer(Self.answer)
        let account = Account("ana")
        let client = try TerraScaleClient(url: server.url, tokenProvider: { _ in await account.current() })
        _ = try await things(client).get("a")
        await account.change(to: nil)
        _ = try? await things(client).get("a")
        XCTAssertEqual(bearers(server), ["Bearer ana", nil])
    }

    func testAnAnswerThatArrivesAfterTheSwitchDoesNotBringBackTheOldAccount() async throws {
        let server = try startServer { request in
            var response = Self.answer(request)
            response.delay = request.headers["authorization"] == "Bearer ana" ? 0.5 : 0
            return response
        }
        let account = Account("ana")
        let client = try TerraScaleClient(url: server.url, tokenProvider: { _ in await account.current() })
        let collection = things(client)
        let slow = Task { try await collection.get("a") }
        while server.requests.isEmpty {
            try await Task.sleep(nanoseconds: 10_000_000)
        }
        await account.change(to: "bob")
        _ = try await slow.value
        _ = try await collection.get("a")
        XCTAssertEqual(bearers(server), ["Bearer ana", "Bearer bob"])
    }

    func testSetTokenDropsTheReadToken() async throws {
        let server = try startServer(Self.answer)
        let client = try TerraScaleClient(url: server.url, token: "ana")
        _ = try await things(client).get("a")
        client.setToken("bob")
        _ = try await things(client).get("a")
        XCTAssertEqual(bearers(server), ["Bearer ana", "Bearer bob"])
    }
}
