import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
import XCTest
import TerraScale

final class RedirectTests: XCTestCase {
    func testWritesDoNotFollowRedirects() async throws {
        let landing = try StubServer { _ in
            var response = StubResponse.document("a")
            response.body = String(response.body.dropLast()) + #","deleted":true}"#
            return response
        }
        defer { landing.stop() }
        let address = "http://localhost:\(landing.port)"
        let data: [String: JSONValue] = ["n": .int(1)]
        let writes: [(String, @Sendable (CollectionHandle<[String: JSONValue]>) async throws -> Void)] = [
            ("insert", { _ = try await $0.insert(data) }),
            ("update", { _ = try await $0.update("a", patch: data) }),
            ("upsert", { _ = try await $0.upsert("a", data: data) }),
            ("delete", { _ = try await $0.delete("a") }),
        ]
        for status in [301, 302, 303, 307, 308] {
            let source = try StubServer { StubResponse(status: status, headers: ["Location": address + $0.path], body: "") }
            defer { source.stop() }
            let things = try TerraScaleClient(url: source.url, token: "secret").db("main").collection("things")
            for (name, write) in writes {
                do {
                    try await write(things)
                    XCTFail("\(status) \(name) was reported as saved")
                } catch let error as TerraScaleError {
                    XCTAssertEqual(error.code, "redirected", "\(status) \(name)")
                    XCTAssertEqual(error.message, "This address redirects to \(address). Use that as the base URL.")
                    XCTAssertEqual(error.status, status)
                    XCTAssertFalse(error.outcomeUnknown)
                }
            }
            XCTAssertEqual(landing.requests.count, 0, "\(status): a write reached the other address")
        }

        let source = try StubServer { StubResponse(status: 307, headers: ["Location": address + $0.path], body: "") }
        defer { source.stop() }
        let things = try TerraScaleClient(url: source.url, token: "secret").db("main").collection("things")
        _ = try await things.get("a")
        do {
            for try await _ in things.watch() {
                break
            }
        } catch {
            XCTAssertEqual((error as? TerraScaleError)?.code, "invalid_event_stream")
        }
        XCTAssertEqual(landing.requests.map(\.method), ["GET", "POST"])
        XCTAssertTrue(landing.requests.allSatisfy { $0.headers["authorization"] == nil }, "a read sent the key to another host")
    }

    func testWritesKeepTheDelegateOfTheSession() async throws {
        let landing = try StubServer { _ in StubResponse.document("a") }
        defer { landing.stop() }
        let address = "http://localhost:\(landing.port)"
        let source = try StubServer { request in
            if request.method == "PATCH" {
                return StubResponse(status: 307, headers: ["Location": address + request.path], body: "")
            }
            return request.headers["authorization"]?.hasPrefix("Basic ") == true
                ? StubResponse.document("a")
                : StubResponse(status: 401, headers: ["WWW-Authenticate": "Basic realm=\"stub\""], body: "")
        }
        defer { source.stop() }
        let delegate = CustomerDelegate()
        let session = URLSession(configuration: .ephemeral, delegate: delegate, delegateQueue: nil)
        defer { session.finishTasksAndInvalidate() }
        let things = try TerraScaleClient(url: source.url, session: session).db("main").collection("things")
        _ = try await things.insert(["n": .int(1)])
        XCTAssertEqual(delegate.challenges, 1)
        _ = try await things.upsert("\u{e5} b/c|d", data: ["n": .int(1)], options: WriteConditionOptions(expectedUpdatedAt: "2026-01-01T00:00:00+00:00"))
        do {
            _ = try await things.update("a", patch: ["n": .int(1)])
            XCTFail("the write was reported as saved")
        } catch let error as TerraScaleError {
            XCTAssertEqual(error.code, "redirected")
            XCTAssertEqual(error.message, "This address redirects to \(address). Use that as the base URL.")
            XCTAssertEqual(error.outcomeUnknown, landing.requests.count == 1)
            #if canImport(FoundationNetworking)
            XCTAssertTrue(error.outcomeUnknown)
            #endif
        }
    }
}

private final class CustomerDelegate: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    private let lock = NSLock()
    private var count = 0

    var challenges: Int {
        lock.lock()
        defer { lock.unlock() }
        return count
    }

    func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        didReceive challenge: URLAuthenticationChallenge,
        completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void
    ) {
        lock.lock()
        count += 1
        lock.unlock()
        completionHandler(.useCredential, URLCredential(user: "a", password: "b", persistence: .none))
    }
}
