import XCTest
import TerraScale

final class SearchTests: SDKTestCase {
    private let page = #"{"items":[{"id":"a","createdAt":"c","updatedAt":"u","data":{"n":1},"score":1.25}],"total":1,"limit":20,"offset":0}"#
    private let hits = #"{"items":[{"id":"a","score":2.5},{"id":"b","score":1}],"total":7,"limit":1000,"offset":2}"#

    func testASearchWithoutAVectorIsACanonicalGet() async throws {
        let page = page
        let hits = hits
        let server = try startServer { StubResponse(body: $0.path.contains("idsOnly") ? hits : page) }
        let collection = try things(TerraScaleClient(url: server.url, token: "t"))

        let found = try await collection.search("red shoes", options: SearchOptions(
            limit: 50,
            offset: 10,
            where: Filter.eq("open", true),
            include: [IncludeSpec(relation: "owner")],
            select: ["title", "n"],
            includeTotal: false,
            match: .any,
            languages: [.pt, .en],
            scores: true
        ))
        XCTAssertEqual(found.items.first?.score, 1.25)
        let ids = try await collection.searchIds("shoes", options: SearchIdsOptions(limit: 1000, offset: 2, match: .any))
        XCTAssertEqual(ids, SearchHits(items: [SearchHit(id: "a", score: 2.5), SearchHit(id: "b", score: 1)], total: 7, limit: 1000, offset: 2))
        _ = try await collection.search("shoes", options: SearchOptions(limit: 20, offset: 0, match: .all, languages: [], scores: false))

        XCTAssertEqual(server.requests.map(\.method), ["GET", "GET", "GET"])
        let base = "/databases/main/collections/things/search?"
        XCTAssertEqual(server.requests.map(\.path), [
            base + "include=owner&includeTotal=false&languages=pt%2Cen&limit=50&match=any&offset=10&q=red%20shoes&scores=true&select=title%2Cn"
                + "&where=%7B%22field%22%3A%22open%22%2C%22op%22%3A%22Eq%22%2C%22value%22%3Atrue%7D",
            base + "idsOnly=true&limit=1000&match=any&offset=2&q=shoes",
            base + "q=shoes",
        ])
    }

    func testASearchWithAVectorIsAPost() async throws {
        let hits = hits
        let server = try startServer { _ in StubResponse(body: hits) }
        _ = try await things(TerraScaleClient(url: server.url, token: "t")).searchIds("shoes", options: SearchIdsOptions(
            limit: 5,
            where: Filter.eq("open", true),
            match: .any,
            languages: [.en],
            vector: SearchVector(field: "embedding", vector: [0.5, -1, 1e-7])
        ))
        let sent = try XCTUnwrap(server.requests.first)
        XCTAssertEqual(sent.method, "POST")
        XCTAssertEqual(sent.path, "/databases/main/collections/things/search")
        XCTAssertEqual(try JSONDecoder().decode(JSONValue.self, from: sent.body), [
            "query": "shoes", "idsOnly": true, "match": "any", "languages": ["en"], "limit": 5,
            "where": ["field": "open", "op": "Eq", "value": true],
            "vector": ["field": "embedding", "vector": [0.5, -1, 1e-7]],
        ])
    }

    func testAnUnusableSearchIsRefusedBeforeItIsSent() async throws {
        let server = try startServer { _ in StubResponse() }
        let collection = try things(TerraScaleClient(url: server.url, token: "t"))
        let errors = [
            try await sdkError { try await collection.search(" ") },
            try await sdkError { try await collection.search("a", options: SearchOptions(limit: 201)) },
            try await sdkError { try await collection.searchIds("a", options: SearchIdsOptions(limit: 1001)) },
            try await sdkError { try await collection.search("a", options: SearchOptions(offset: -1)) },
            try await sdkError { try await collection.search("a", options: SearchOptions(vector: SearchVector(field: "v", vector: [.infinity]))) },
        ]
        XCTAssertEqual(errors.map(\.code), Array(repeating: "validation_error", count: errors.count))
        XCTAssertTrue(server.requests.isEmpty)
    }

    func testAComplexQueryBodyHoldsEveryPart() async throws {
        let page = page
        let server = try startServer { _ in StubResponse(body: page) }
        _ = try await things(TerraScaleClient(url: server.url, token: "t")).query()
            .where(Filter.or([Filter.in("tag", ["a", 2]), Filter.gt("price", 1.5)]))
            .include("lines", as: "rows", where: Filter.exists("sku"), sort: [SortSpec(field: "n", direction: .desc)], limit: 3, include: [IncludeSpec(relation: "item")])
            .sort("n")
            .select(["title"])
            .select(as: "less", Expr.neg(Expr.field("n")))
            .limit(5).offset(2).cursor("next").includeTotal(false)
            .run()
        let sent = try XCTUnwrap(server.requests.first)
        XCTAssertEqual(sent.path, "/databases/main/collections/things/query")
        XCTAssertEqual(try JSONDecoder().decode(JSONValue.self, from: sent.body), [
            "where": ["op": "Or", "children": [
                ["op": "In", "field": "tag", "value": ["a", 2]],
                ["op": "Gt", "field": "price", "value": 1.5],
            ]],
            "include": [[
                "relation": "lines", "as": "rows", "where": ["op": "Exists", "field": "sku", "value": true],
                "sort": [["field": "n", "direction": "Desc"]], "limit": 3, "include": [["relation": "item"]],
            ]],
            "sort": [["field": "n", "direction": "Asc"]],
            "select": ["title", ["as": "less", "expr": ["op": "Neg", "args": [["field": "n"]]]]],
            "limit": 5, "offset": 2, "cursor": "next", "includeTotal": false,
        ])
    }
}
