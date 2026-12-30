import XCTest
import TerraScale

private final class AtomicBox<T>: @unchecked Sendable {
    private let lock = NSLock()
    private var storage: T

    init(_ value: T) {
        self.storage = value
    }

    func get() -> T {
        lock.lock()
        defer { lock.unlock() }
        return storage
    }

    func modify<R>(_ body: (inout T) -> R) -> R {
        lock.lock()
        defer { lock.unlock() }
        return body(&storage)
    }
}

final class QueueAutoBatchTests: SDKTestCase {
    func testOverlappingSendsCoalesceAndRespectAutoBatchOff() async throws {
        let sendCount = AtomicBox(0)
        let batchCount = AtomicBox(0)
        let sem = DispatchSemaphore(value: 0)
        let server = try startServer { req in
            if req.path.hasSuffix("/send") {
                let sid = sendCount.modify { v in v += 1; return v }
                if sid <= 16 {
                    _ = sem.wait(timeout: .now() + 2)
                }
                return StubResponse(body: "{\"id\":\"s_\(sid)\",\"duplicate\":false}")
            }
            if req.path.hasSuffix("/batch") && !req.path.hasSuffix("/ack/batch") {
                let bid = batchCount.modify { v in v += 1; return v }
                let msgs = (req.json["messages"] as? [Any]) ?? []
                let items = (0..<msgs.count).map { "{\"id\":\"b_\(bid)_\($0)\",\"duplicate\":false}" }.joined(separator: ",")
                return StubResponse(body: "{\"messages\":[\(items)]}")
            }
            return StubResponse.failure(404, code: "not_found")
        }

        let client = try TerraScaleClient(url: server.url, token: "t")
        let q = client.db("main").queue("jobs")
        let results = try await withThrowingTaskGroup(of: QueueSent.self, returning: [QueueSent].self) { group in
            for i in 0..<60 {
                group.addTask {
                    try await q.send(.object(["i": .int(Int64(i))]))
                }
            }
            try await Task.sleep(nanoseconds: 150_000_000)
            for _ in 0..<16 { sem.signal() }
            var out: [QueueSent] = []
            for try await s in group { out.append(s) }
            return out
        }
        await client.close()
        XCTAssertEqual(results.count, 60)
        XCTAssertEqual(Set(results.map { $0.id }).count, 60)
        XCTAssertEqual(sendCount.get(), 16)
        XCTAssertGreaterThanOrEqual(batchCount.get(), 1)

        sendCount.modify { $0 = 0 }
        batchCount.modify { $0 = 0 }
        for _ in 0..<16 { sem.signal() }
        let noBatch = try TerraScaleClient(url: server.url, token: "t", autoBatch: false)
        let q2 = noBatch.db("main").queue("jobs")
        try await withThrowingTaskGroup(of: QueueSent.self) { group in
            for i in 0..<10 {
                group.addTask { try await q2.send(.object(["i": .int(Int64(i))])) }
            }
            for try await _ in group {}
        }
        await noBatch.close()
        XCTAssertEqual(sendCount.get(), 10)
        XCTAssertEqual(batchCount.get(), 0)
    }

    func testBatch400FallsBackAndAckLost409AndExtraEndpoints() async throws {
        let sendStarted = AtomicBox(0)
        let ackStarted = AtomicBox(0)
        let semSend = DispatchSemaphore(value: 0)
        let semAck = DispatchSemaphore(value: 0)
        let server = try startServer { req in
            if req.method == "GET" && req.path == "/databases/main/queues/jobs/metrics?range=1h" {
                return StubResponse(body: #"{"projectId":"p1","database":"main","queue":"jobs","range":"1h","totals":{},"previousTotals":{},"series":[]}"#)
            }
            if req.method == "GET" && req.path == "/databases/main/queues/jobs/errors" {
                return StubResponse(body: #"{"projectId":"p1","database":"main","queue":"jobs","scanned":0,"truncated":false,"groups":[]}"#)
            }
            if req.method == "GET" && req.path == "/projects/p1/queues?limit=10&sort=name" {
                return StubResponse(body: #"{"projectId":"p1","queues":[]}"#)
            }
            if req.method == "GET" && req.path == "/projects/p1/queue-metrics?range=1h" {
                return StubResponse(body: #"{"projectId":"p1","range":"1h","totals":{},"previousTotals":{},"series":[],"topByVolume":[],"topByFailures":[],"topByWaitingTime":[]}"#)
            }
            if req.method == "POST" && req.path == "/databases/main/transactions" {
                return StubResponse(body: #"{"results":[{"op":"Enqueue","collection":"jobs","id":"m9"}]}"#)
            }
            if req.path.hasSuffix("/ack/batch") {
                let msgs = (req.json["messages"] as? [[String: Any]]) ?? []
                let hasLost = msgs.contains { ($0["id"] as? String) == "lost1" }
                let acked = msgs.count - (hasLost ? 1 : 0)
                let lostJSON = hasLost ? "[\"lost1\"]" : "[]"
                return StubResponse(body: "{\"acknowledged\":\(acked),\"lost\":\(lostJSON)}")
            }
            if req.path.hasSuffix("/ack") {
                let aid = ackStarted.modify { v in v += 1; return v }
                if aid <= 16 { _ = semAck.wait(timeout: .now() + 2) }
                let id = (req.json["id"] as? String) ?? ""
                if id == "lost1" {
                    return StubResponse.failure(409, code: "lease_lost")
                }
                return StubResponse(body: "{\"id\":\"\(id)\"}")
            }
            if req.path.hasSuffix("/batch") {
                let msgs = (req.json["messages"] as? [[String: Any]]) ?? []
                let hasBad = msgs.contains { (($0["body"] as? [String: Any])?["bad"] as? Bool) == true }
                if hasBad {
                    return StubResponse.failure(400, code: "validation_error")
                }
                let items = (0..<msgs.count).map { "{\"id\":\"b_\($0)\",\"duplicate\":false}" }.joined(separator: ",")
                return StubResponse(body: "{\"messages\":[\(items)]}")
            }
            if req.path.hasSuffix("/send") {
                let body = req.json["body"] as? [String: Any]
                if (body?["bad"] as? Bool) == true {
                    return StubResponse.failure(400, code: "validation_error")
                }
                let sid = sendStarted.modify { v in v += 1; return v }
                if sid <= 16 { _ = semSend.wait(timeout: .now() + 2) }
                return StubResponse(body: "{\"id\":\"ok_\(sid)\",\"duplicate\":false}")
            }
            return StubResponse.failure(404, code: "not_found")
        }

        let client = try TerraScaleClient(url: server.url, token: "t")
        let db = client.db("main")
        let q = db.queue("jobs")
        let metrics = try await q.metrics(range: "1h")
        XCTAssertEqual(metrics.range, "1h")
        let errs = try await q.errors()
        XCTAssertEqual(errs.scanned, 0)
        let pq = try await client.listProjectQueues(projectId: "p1", options: ProjectQueueListOptions(limit: 10, sort: .name))
        XCTAssertEqual(pq.projectId, "p1")
        let pm = try await client.getProjectQueueMetrics(projectId: "p1", range: "1h")
        XCTAssertEqual(pm.range, "1h")
        let tx = try await db.transaction([.enqueue(queue: "jobs", body: .object(["x": .int(1)]))])
        XCTAssertEqual(tx.results[0].id, "m9")

        let sendFailures = await withTaskGroup(of: (Int, Int?).self, returning: [(Int, Int?)].self) { group in
            for i in 0..<48 {
                group.addTask {
                    do {
                        let payload: JSONValue = i == 40 ? .object(["bad": .bool(true)]) : .object(["i": .int(Int64(i))])
                        _ = try await q.send(payload)
                        return (i, nil)
                    } catch let e as TerraScaleError {
                        return (i, e.status)
                    } catch {
                        return (i, -1)
                    }
                }
            }
            try? await Task.sleep(nanoseconds: 150_000_000)
            for _ in 0..<16 { semSend.signal() }
            var out: [(Int, Int?)] = []
            for await r in group { out.append(r) }
            return out
        }
        let badSends = sendFailures.filter { $0.1 != nil }
        XCTAssertEqual(badSends.count, 1)
        XCTAssertEqual(badSends[0].0, 40)
        XCTAssertEqual(badSends[0].1, 400)

        let ackFailures = await withTaskGroup(of: String?.self, returning: [String].self) { group in
            for i in 0..<48 {
                group.addTask {
                    let id = i == 40 ? "lost1" : "m\(i)"
                    do {
                        _ = try await q.ack(id: id, lease: "l\(i)")
                        return nil
                    } catch let e as TerraScaleError {
                        XCTAssertEqual(e.status, 409)
                        return e.code
                    } catch {
                        return "other"
                    }
                }
            }
            try? await Task.sleep(nanoseconds: 150_000_000)
            for _ in 0..<16 { semAck.signal() }
            var out: [String] = []
            for await r in group {
                if let r { out.append(r) }
            }
            return out
        }
        XCTAssertEqual(ackFailures, [terraScaleQueueCodeLeaseLost])
        await client.close()
    }
}
