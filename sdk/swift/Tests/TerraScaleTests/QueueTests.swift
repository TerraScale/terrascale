import XCTest
import TerraScale

private struct JobPayload: Codable, Sendable, Equatable {
    let task: String
    let n: Int
}

private final class LockedList<T>: @unchecked Sendable {
    private let lock = NSLock()
    private var items: [T] = []

    func append(_ value: T) {
        lock.lock()
        items.append(value)
        lock.unlock()
    }

    var all: [T] {
        lock.lock()
        defer { lock.unlock() }
        return items
    }
}

final class QueueTests: SDKTestCase {
    func testSendOmitsAbsentFieldsAndPlacesBodyFirst() async throws {
        let server = try startServer { req in
            if req.method == "POST" && req.path == "/databases/main/queues/jobs/send" {
                return StubResponse(body: #"{"id":"m1","duplicate":false}"#)
            }
            return StubResponse.failure(404, code: "not_found")
        }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let q = client.db("main").queue("jobs", as: JobPayload.self)
        let sent = try await q.send(JobPayload(task: "email", n: 1))
        XCTAssertEqual(sent.id, "m1")
        XCTAssertFalse(sent.duplicate)
        let raw = String(decoding: server.requests[0].body, as: UTF8.self)
        XCTAssertTrue(raw.hasPrefix("{\"body\":"), "expected body first, got \(raw)")
        XCTAssertFalse(raw.contains("delayMs"))
        XCTAssertFalse(raw.contains("deliverAt"))
        XCTAssertFalse(raw.contains("deduplicationId"))
        XCTAssertFalse(raw.contains("group"))
    }

    func testAllQueueOperationsHitExpectedRoutes() async throws {
        let server = try startServer { req in
            switch (req.method, req.path) {
            case ("GET", "/databases/main/queues?limit=10"):
                return StubResponse(body: #"{"queues":[{"name":"jobs","ready":1,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":1,"acknowledged":0}]}"#)
            case ("GET", "/databases/main/queues/jobs"):
                return StubResponse(body: #"{"name":"jobs","ready":1,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":1,"acknowledged":0}"#)
            case ("POST", "/databases/main/queues/jobs/batch"):
                return StubResponse(body: #"{"messages":[{"id":"m1","duplicate":false},{"id":"m2","duplicate":true}]}"#)
            case ("POST", "/databases/main/queues/jobs/receive"):
                return StubResponse(body: #"{"messages":[{"id":"m1","body":{"task":"a","n":2},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2026-01-01T00:00:30Z"}]}"#)
            case ("POST", "/databases/main/queues/jobs/ack"):
                return StubResponse(body: #"{"id":"m1"}"#)
            case ("POST", "/databases/main/queues/jobs/ack/batch"):
                return StubResponse(body: #"{"acknowledged":1,"lost":["m2"]}"#)
            case ("POST", "/databases/main/queues/jobs/extend"):
                return StubResponse(body: #"{"id":"m1","expiresAt":"2026-01-01T00:01:00Z"}"#)
            case ("POST", "/databases/main/queues/jobs/retry"):
                return StubResponse(body: #"{"id":"m1","expiresAt":"2026-01-01T00:00:10Z"}"#)
            case ("PATCH", "/databases/main/queues/jobs"):
                return StubResponse(body: #"{"name":"jobs","ready":1,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":7,"visibilitySeconds":45,"enqueued":1,"acknowledged":0}"#)
            case ("GET", "/databases/main/queues/jobs/messages?state=dead&limit=5&cursor=c1"):
                return StubResponse(body: #"{"messages":[{"id":"m1","body":{"task":"a","n":2},"state":"dead","attempt":5,"enqueuedAt":"2026-01-01T00:00:00Z","lastError":"boom"}],"nextCursor":"c2"}"#)
            case ("GET", "/databases/main/queues/jobs/messages/m1"):
                return StubResponse(body: #"{"id":"m1","body":{"task":"a","n":2},"state":"ready","attempt":0,"enqueuedAt":"2026-01-01T00:00:00Z"}"#)
            case ("POST", "/databases/main/queues/jobs/replay"):
                return StubResponse(body: #"{"replayed":1,"notFound":[]}"#)
            case ("POST", "/databases/main/queues/jobs/purge"):
                return StubResponse(body: #"{"purged":3}"#)
            case ("DELETE", "/databases/main/queues/jobs?force=true"):
                return StubResponse(body: #"{"name":"jobs","deleted":true,"deletedMessages":4}"#)
            default:
                return StubResponse.failure(404, code: "not_found")
            }
        }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let db = client.db("main")
        let q = db.queue("jobs", as: JobPayload.self)

        let listed = try await db.listQueues(options: QueueListOptions(limit: 10))
        XCTAssertEqual(listed.queues.count, 1)
        let stats = try await q.get()
        XCTAssertEqual(stats.name, "jobs")
        let batch = try await q.sendBatch([
            QueueBatchMessage(body: JobPayload(task: "a", n: 1)),
            QueueBatchMessage(body: JobPayload(task: "b", n: 2), deduplicationId: "d2", group: "g1"),
        ])
        XCTAssertEqual(batch.count, 2)
        XCTAssertTrue(batch[1].duplicate)

        let msgs = try await q.receive(options: QueueReceiveOptions(limit: 5, waitMs: 1000, visibilitySeconds: 30))
        XCTAssertEqual(msgs.count, 1)
        XCTAssertEqual(msgs[0].body.task, "a")
        let ack1 = try await msgs[0].ack()
        XCTAssertEqual(ack1.id, "m1")
        let acked = try await q.ackBatch([msgs[0].ref, QueueLeaseRef(id: "m2", lease: "l2")])
        XCTAssertEqual(acked.acknowledged, 1)
        XCTAssertEqual(acked.lost, ["m2"])
        let ext = try await msgs[0].extend(options: QueueExtendOptions(visibilitySeconds: 60))
        XCTAssertEqual(ext.expiresAt, "2026-01-01T00:01:00Z")
        let ret = try await msgs[0].retry(options: QueueRetryOptions(delayMs: 1000, error: "boom"))
        XCTAssertEqual(ret.id, "m1")

        let configured = try await q.configure(QueueConfiguration(maxAttempts: 7))
        XCTAssertEqual(configured.maxAttempts, 7)
        let patchData = server.requests.last { $0.method == "PATCH" }!.body
        let patchBody = String(data: patchData, encoding: .utf8)
        XCTAssertEqual(patchBody, "{\"maxAttempts\":7}")

        let browsed = try await q.listMessages(options: QueueBrowseOptions(state: .dead, limit: 5, cursor: "c1"))
        XCTAssertEqual(browsed.nextCursor, "c2")
        XCTAssertEqual(browsed.messages[0].state, QueueMessageState.dead)
        let gotMsg = try await q.getMessage("m1")
        XCTAssertEqual(gotMsg.id, "m1")
        let r1 = try await q.replay(QueueReplayRequest.single("m1"))
        XCTAssertEqual(r1.replayed, 1)
        let r2 = try await q.replay(QueueReplayRequest.batch(["m1"]))
        XCTAssertEqual(r2.replayed, 1)
        let r3 = try await q.replay(QueueReplayRequest.all)
        XCTAssertEqual(r3.replayed, 1)
        let purged = try await q.purge(QueuePurgeState.dead)
        XCTAssertEqual(purged.purged, 3)
        let deleted = try await q.delete(options: QueueDeleteOptions(force: true))
        XCTAssertTrue(deleted.deleted)
    }

    func testConsumeBatchesAcksRetriesErrorsAndDrainsOnCancel() async throws {
        let ackedIds = LockedList<String>()
        let retried = LockedList<[String: Any]>()
        let receiveCalls = LockedList<Int>()
        let server = try startServer { req in
            if req.path.hasSuffix("/receive") {
                receiveCalls.append(1)
                if receiveCalls.all.count == 1 {
                    return StubResponse(body: #"{"messages":[{"id":"ok1","body":{"n":1},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l1","expiresAt":"2099-01-01T00:00:00Z"},{"id":"bad1","body":{"n":2},"attempt":1,"enqueuedAt":"2026-01-01T00:00:00Z","lease":"l2","expiresAt":"2099-01-01T00:00:00Z"}]}"#)
                }
                return StubResponse(body: #"{"messages":[]}"#, delay: 0.03)
            }
            if req.path.hasSuffix("/ack/batch") {
                let items = (req.json["messages"] as? [[String: String]]) ?? []
                for item in items {
                    if let id = item["id"] {
                        ackedIds.append(id)
                    }
                }
                return StubResponse(body: "{\"acknowledged\":\(items.count),\"lost\":[]}")
            }
            if req.path.hasSuffix("/retry") {
                retried.append(req.json)
                return StubResponse(body: #"{"id":"bad1"}"#)
            }
            return StubResponse.failure(404, code: "not_found")
        }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let q = client.db("main").queue("jobs")
        struct Boom: Error, CustomStringConvertible { var description: String { "swift boom" } }
        let started = expectation(description: "both handlers started")
        started.expectedFulfillmentCount = 2
        let (finish, gate) = AsyncStream<Void>.makeStream()
        let task = Task<QueueConsumeSummary, Error> {
            try await q.consume(
                options: QueueConsumeOptions(
                    concurrency: 2,
                    waitMs: 50,
                    autoExtend: false,
                    fixedRetryDelayMs: 10
                )
            ) { msg in
                started.fulfill()
                if msg.id == "bad1" {
                    throw Boom()
                }
                for await _ in finish {}
                return QueueDecision.ack
            }
        }
        await fulfillment(of: [started], timeout: 5)
        task.cancel()
        gate.finish()
        let summary = try await task.value
        XCTAssertEqual(summary.received, 2)
        XCTAssertEqual(summary.acknowledged, 1)
        XCTAssertEqual(summary.retried, 1)
        XCTAssertEqual(summary.failed, 1)
        XCTAssertEqual(ackedIds.all, ["ok1"])
        XCTAssertEqual(retried.all.count, 1)
        XCTAssertEqual(retried.all.first?["id"] as? String, "bad1")
        XCTAssertEqual(retried.all.first?["error"] as? String, "swift boom")
    }
}
