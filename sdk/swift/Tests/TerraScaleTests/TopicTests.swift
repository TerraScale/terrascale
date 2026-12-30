import XCTest
import TerraScale

final class TopicTests: SDKTestCase {
    func testTopicsAndQueueSettingsUseTheExpectedRequests() async throws {
        let stats = #"{"name":"mail","ready":0,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":0,"acknowledged":0,"paused":true,"deduplicationSeconds":60,"contentDeduplication":true,"maxInFlight":10,"rateLimit":{"messages":5,"seconds":2},"topics":[{"topic":"orders","filter":{"country":"BR"}}]}"#
        let server = try startServer { req in
            switch (req.method, req.path) {
            case ("GET", "/databases/main/topics"):
                return StubResponse(body: #"{"topics":[{"topic":"orders","queues":[{"queue":"mail"}]}]}"#)
            case ("GET", "/databases/main/topics/orders"):
                return StubResponse(body: #"{"topic":"orders","queues":[{"queue":"mail","filter":{"country":"BR"}}]}"#)
            case ("POST", "/databases/main/topics/orders/publish"):
                return StubResponse(body: #"{"queues":[{"queue":"mail","id":"m1","duplicate":false}]}"#)
            case ("POST", "/databases/main/topics/orders/batch"):
                return StubResponse(body: #"{"messages":[{"queues":[]},{"queues":[{"queue":"mail","id":"m2","duplicate":true}]}]}"#)
            case ("PUT", "/databases/main/topics/orders/queues/mail"),
                 ("DELETE", "/databases/main/topics/orders/queues/mail"),
                 ("PATCH", "/databases/main/queues/mail"):
                return StubResponse(body: stats)
            case ("DELETE", "/databases/main/queues/mail/messages/m1"):
                return StubResponse(body: #"{"id":"m1"}"#)
            case ("POST", "/databases/main/queues/mail/receive"):
                return StubResponse(body: #"{"messages":[],"acknowledged":1,"lost":["m9"]}"#)
            case ("POST", "/databases/main/queues/mail/send"):
                return StubResponse(body: #"{"id":"m3","duplicate":true,"replaced":"m2"}"#)
            case ("POST", "/databases/main/transactions"):
                return StubResponse(body: #"{"results":[]}"#)
            default:
                return StubResponse.failure(404, code: "not_found")
            }
        }
        func last() -> String {
            String(decoding: server.requests[server.requests.count - 1].body, as: UTF8.self)
        }
        let client = try TerraScaleClient(url: server.url, token: "t")
        let db = client.db("main")
        let topic = db.topic("orders")
        let body: JSONValue = .object(["country": .string("BR")])
        let topics = try await db.listTopics()
        XCTAssertEqual(topics[0].queues[0].queue, "mail")
        let described = try await topic.get()
        XCTAssertEqual(described.queues[0].filter?["country"], .string("BR"))

        let published = try await topic.publish(body, options: QueueSendOptions(priority: 9, expiresInMs: 60_000))
        XCTAssertEqual(published.queues[0].id, "m1")
        XCTAssertEqual(last(), #"{"body":{"country":"BR"},"priority":9,"expiresInMs":60000}"#)
        let batch = try await topic.publishBatch([QueueBatchMessage(body: body), QueueBatchMessage(body: body, deduplicationId: "a")])
        XCTAssertTrue(batch[1].queues[0].duplicate)

        let subscribed = try await topic.subscribe("mail", filter: ["total": .object(["gte": .int(100)])])
        XCTAssertEqual(last(), #"{"filter":{"total":{"gte":100}}}"#)
        XCTAssertEqual(subscribed.topics?[0].topic, "orders")
        XCTAssertEqual(subscribed.rateLimit, QueueRateLimit(messages: 5, seconds: 2))
        _ = try await topic.unsubscribe("mail")

        let queue = db.queue("mail", autoBatch: false)
        let paused = try await queue.pause()
        XCTAssertTrue(paused.paused)
        XCTAssertEqual(last(), #"{"paused":true}"#)
        _ = try await queue.configure(
            QueueConfiguration(
                deduplicationSeconds: 60,
                contentDeduplication: true,
                maxInFlight: 10,
                rateLimit: QueueRateLimit(messages: 5, seconds: 2)
            )
        )
        XCTAssertEqual(
            last(),
            #"{"deduplicationSeconds":60,"contentDeduplication":true,"maxInFlight":10,"rateLimit":{"messages":5,"seconds":2}}"#
        )
        let canceled = try await queue.cancel("m1")
        XCTAssertEqual(canceled.id, "m1")
        let exchange = try await queue.ackAndReceive(
            [QueueLeaseRef(id: "m1", lease: "l1"), QueueLeaseRef(id: "m9", lease: "l9")],
            options: QueueReceiveOptions(limit: 250)
        )
        XCTAssertEqual(exchange.acknowledged, 1)
        XCTAssertEqual(exchange.lost, ["m9"])
        XCTAssertEqual(last(), #"{"limit":250,"ack":[{"id":"m1","lease":"l1"},{"id":"m9","lease":"l9"}]}"#)
        let replaced = try await queue.send(body, options: QueueSendOptions(deduplicationId: "a", replaceDuplicate: true))
        XCTAssertEqual(replaced.replaced, "m2")
        XCTAssertTrue(last().contains(#""onDuplicate":"replace""#))
        do {
            _ = try await queue.send(body, options: QueueSendOptions(group: "g", priority: 1))
            XCTFail("a group message with a priority was accepted")
        } catch let error as TerraScaleError {
            XCTAssertEqual(error.code, "validation_error")
        }

        _ = try await db.transaction([.publish(topic: "orders", body: .int(1), priority: 3)])
        XCTAssertTrue(last().contains(#""op":"Publish""#))
        XCTAssertTrue(last().contains(#""priority":3"#))
        await client.close()
    }
}
