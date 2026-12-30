namespace TerraScale.Docs.Pages.ViewModels;

internal static class QueryingSnippets
{
    public const string S01 = """
        /databases/{database}/collections/{collection}
        """;

    public const string S02 = """
        curl -s -G "$TS_URL/databases/main/collections/posts/documents" \
          -H "Authorization: Bearer $TS_KEY" \
          --data-urlencode 'where={"published":true,"views":{"$gte":100}}' \
          --data-urlencode 'sort=-views' \
          --data-urlencode 'include=author' \
          --data-urlencode 'select=title,views' \
          --data-urlencode 'limit=20'
        """;

    public const string S03 = """
        GET /databases/main/collections/posts/documents/01JFPOST...?include=author,comments&select=title,views
        """;

    public const string S04 = """
        curl -s -G "$TS_URL/databases/main/collections/posts/count" \
          -H "Authorization: Bearer $TS_KEY" \
          --data-urlencode 'where={"status":"open","$or":[{"priority":"high"},{"score":{"$gte":10}}]}'
        """;

    public const string S05 = """
        { "count": 12 }
        """;

    public const string S06 = """
        {
          "where": { "published": true, "views": { "$gte": 10 } },
          "sort": ["-views", "title"],
          "include": ["author"],
          "select": ["title", "views"],
          "limit": 50,
          "offset": 0
        }
        """;

    public const string S07 = """
        {
          "items": [
            {
              "id": "01JF...",
              "createdAt": "2026-12-03T10:00:10+00:00",
              "updatedAt": "2026-12-03T10:00:10+00:00",
              "data": { "title": "Hello TerraScale", "views": 42 }
            }
          ],
          "total": 1,
          "limit": 50,
          "offset": 0
        }
        """;

    public const string S08 = """
        {
          "where": { "published": true },
          "sort": ["-createdAt"],
          "limit": 100,
          "includeTotal": false,
          "cursor": "eyJrIjpbIjIwMjYtMTItMDNUMTA6MDA6MTAr..."
        }
        """;

    public const string S09 = """
        {
          "status": "open",
          "score": { "$gte": 10, "$lt": 100 },
          "$or": [
            { "priority": "high" },
            { "tags": { "$arrayContains": "urgent" } }
          ]
        }
        """;

    public const string S10 = """
        {
          "op": "And",
          "children": [
            { "op": "Eq", "field": "status", "value": "open" },
            { "op": "And", "children": [
              { "op": "Gte", "field": "score", "value": 10 },
              { "op": "Lt", "field": "score", "value": 100 }
            ]},
            { "op": "Or", "children": [
              { "op": "Eq", "field": "priority", "value": "high" },
              { "op": "ArrayContains", "field": "tags", "value": "urgent" }
            ]}
          ]
        }
        """;

    public const string S11 = """
        { "posts": { "$relation": { "views": { "$gt": 1000 } } } }
        """;

    public const string S12 = """
        { "$relation": { "name": "posts", "where": { "views": { "$gt": 1000 } } } }
        """;

    public const string S13 = """
        {
          "op": "Eq",
          "field": "title",
          "value": "Hello",
          "children": null,
          "relationName": null,
          "relationFilter": null
        }
        """;

    public const string S14 = """
        {
          "where": {
            "op": "And",
            "children": [
              { "op": "Eq", "field": "published", "value": true },
              {
                "op": "Or",
                "children": [
                  { "op": "Gte", "field": "views", "value": 1000 },
                  { "op": "Eq", "field": "meta.featured", "value": true }
                ]
              },
              { "op": "Not", "children": [{ "op": "Contains", "field": "title", "value": "draft" }] }
            ]
          },
          "sort": [
            { "field": "views", "direction": "Desc" },
            { "field": "title", "direction": "Asc" }
          ],
          "select": ["title", "views"],
          "limit": 20,
          "offset": 40
        }
        """;

    public const string S15 = """
        {
          "where": {
            "published": true,
            "$or": [{ "views": { "$gte": 1000 } }, { "meta.featured": true }],
            "$not": { "title": { "$contains": "draft" } }
          },
          "sort": ["-views", "title"],
          "select": ["title", "views"],
          "limit": 20,
          "offset": 40
        }
        """;

    public const string S16 = """
        {
          "include": ["author"]
        }
        """;

    public const string S17 = """
        {
          "id": "01JFPOST...",
          "createdAt": "2026-12-03T10:00:10+00:00",
          "updatedAt": "2026-12-03T10:00:10+00:00",
          "data": {
            "title": "Hello TerraScale",
            "author_id": "01JFAUTH...",
            "author": {
              "id": "01JFAUTH...",
              "createdAt": "2026-12-03T09:58:00+00:00",
              "updatedAt": "2026-12-03T09:58:00+00:00",
              "name": "Ada",
              "email": "ada@example.com"
            }
          }
        }
        """;

    public const string S18 = """
        {
          "include": [
            {
              "relation": "posts",
              "as": "latest_posts",
              "where": { "published": true },
              "sort": ["-createdAt"],
              "limit": 5,
              "include": [{ "relation": "comments", "limit": 3 }]
            }
          ]
        }
        """;

    public const string S19 = """
        { "where": { "posts": { "$relation": { "views": { "$gt": 1000 } } } } }
        """;

    public const string S20 = """
        {
          "where": {
            "op": "Relation",
            "relationName": "posts",
            "relationFilter": { "op": "Gt", "field": "views", "value": 1000 }
          }
        }
        """;

    public const string S21 = """
        {
          "where": { "published": true },
          "groupBy": ["author_id"],
          "metrics": [
            { "as": "posts", "function": "Count" },
            { "as": "total_views", "function": "Sum", "field": "views" },
            { "as": "avg_rating", "function": "Avg", "field": "rating" },
            { "as": "first_post", "function": "Min", "field": "createdAt" },
            { "as": "best_rating", "function": "Max", "field": "rating" }
          ]
        }
        """;

    public const string S22 = """
        {
          "rows": [
            {
              "author_id": "01JFAUTH...",
              "posts": 12,
              "total_views": 48210,
              "avg_rating": 4.6,
              "first_post": "2026-01-14T08:00:00+00:00",
              "best_rating": 5
            }
          ]
        }
        """;

    public const string S23 = """
        {
          "query": "hybrid documents",
          "where": { "published": true },
          "include": ["author"],
          "select": ["title", "views"],
          "limit": 20,
          "offset": 0,
          "includeTotal": false
        }
        """;

    public const string AnySearch = """
        {
          "query": "avaliacoes contratos",
          "match": "any",
          "languages": ["pt", "en"],
          "idsOnly": true,
          "where": { "published": true },
          "limit": 1000
        }
        """;

    public const string AnySearchResponse = """
        {
          "items": [
            { "id": "01JFPOST1...", "score": 2.43 },
            { "id": "01JFPOST2...", "score": 1.61 }
          ],
          "total": 2,
          "limit": 1000,
          "offset": 0
        }
        """;

    public const string HybridSearch = """
        {
          "query": "refund policy",
          "match": "any",
          "vector": { "field": "embedding", "vector": [0.12, -0.04, 0.33] },
          "where": { "status": "open" },
          "select": ["title"],
          "limit": 20
        }
        """;

    public const string S24 = """
        curl -s -G "$TS_URL/databases/main/collections/posts/search" \
          -H "Authorization: Bearer $TS_KEY" \
          --data-urlencode 'q=hybrid documents' \
          --data-urlencode 'where={"published":true}' \
          --data-urlencode 'include=author' \
          --data-urlencode 'select=title,views' \
          --data-urlencode 'limit=20'
        """;

    public const string S25 = """
        {
          "documents": [
            { "title": "First", "author_id": "ada" },
            { "id": "second", "title": "Second", "author_id": "ada" }
          ]
        }
        """;

    public const string S26 = """
        {
          "items": [
            { "id": "01JFNEW...", "createdAt": "...", "updatedAt": "...", "data": { "title": "First", "author_id": "ada" } },
            { "id": "second", "createdAt": "...", "updatedAt": "...", "data": { "title": "Second", "author_id": "ada" } }
          ],
          "count": 2
        }
        """;

    public const string S27 = """
        {
          "where": { "updatedAt": { "$lt": "2026-01-01T00:00:00Z" } },
          "set": { "archived": true }
        }
        """;

    public const string S28 = """
        { "matched": 12, "affected": 12, "ids": ["01JF...", "01JF..."] }
        """;

    public const string S29 = """
        {
          "operations": [
            { "op": "Create", "collection": "authors", "id": "grace", "data": { "name": "Grace", "email": "grace@example.com" } },
            { "op": "Create", "collection": "posts", "data": { "title": "Compilers", "author_id": "grace" } },
            { "op": "Update", "collection": "posts", "id": "01JFPOST...", "data": { "views": 1001 } },
            { "op": "Upsert", "collection": "authors", "id": "ada", "data": { "name": "Ada Lovelace", "email": "ada@example.com" } },
            { "op": "Delete", "collection": "comments", "id": "01JFCMT..." }
          ]
        }
        """;

    public const string S30 = """
        {
          "results": [
            { "op": "Create", "collection": "authors", "id": "grace", "document": { "id": "grace", "createdAt": "...", "updatedAt": "...", "data": { "name": "Grace", "email": "grace@example.com" } } },
            { "op": "Create", "collection": "posts", "id": "01JFNEW...", "document": { "id": "01JFNEW...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Compilers", "author_id": "grace" } } },
            { "op": "Update", "collection": "posts", "id": "01JFPOST...", "document": { "id": "01JFPOST...", "createdAt": "...", "updatedAt": "...", "data": { "views": 1001 } } },
            { "op": "Upsert", "collection": "authors", "id": "ada", "document": { "id": "ada", "createdAt": "...", "updatedAt": "...", "data": { "name": "Ada Lovelace", "email": "ada@example.com" } } },
            { "op": "Delete", "collection": "comments", "id": "01JFCMT..." }
          ]
        }
        """;

    public const string DatabaseExport = """
        {"collection":"authors","id":"ada","createdAt":"...","updatedAt":"...","data":{"name":"Ada Lovelace"}}
        {"collection":"posts","id":"p1","createdAt":"...","updatedAt":"...","data":{"title":"First","views":12}}
        {"end":true,"documents":2}
        """;

    public const string S31 = """
        curl -s -G "$TS_URL/databases/main/collections/posts/export" \
          -H "Authorization: Bearer $TS_KEY" \
          --data-urlencode 'format=ndjson' \
          --data-urlencode 'where={"published":true}' \
          --data-urlencode 'sort=-createdAt' \
          --data-urlencode 'select=title,views' \
          --data-urlencode 'limit=20000' \
          -o posts.ndjson
        """;

    public const string S32 = """
        HTTP/1.1 200 OK
        Content-Type: application/x-ndjson; charset=utf-8
        Content-Disposition: attachment; filename=posts.ndjson
        Cache-Control: no-store
        X-Content-Type-Options: nosniff

        {"id":"01JFA...","createdAt":"...","updatedAt":"...","data":{"title":"First","views":12}}
        {"id":"01JFB...","createdAt":"...","updatedAt":"...","data":{"title":"Second","views":7}}
        """;

    public const string S33 = """
        curl -s "$TS_URL/databases/main/collections/tickets/vector-search" \
          -H "Authorization: Bearer $TS_KEY" \
          -H "Content-Type: application/json" \
          -d '{
            "field": "embedding",
            "vector": [0.12, -0.48, 0.86],
            "where": { "status": "open" },
            "limit": 3
          }'
        """;

    public const string S34 = """
        {
          "items": [
            { "id": "ticket_812", "score": 0.9731 },
            { "id": "ticket_144", "score": 0.9126 },
            { "id": "ticket_530", "score": 0.9126 }
          ]
        }
        """;

    public const string S35 = """
        {
          "where": {
            "op": "And",
            "children": [
              { "op": "In", "fields": ["location", "variant"], "value": [["north", "red"], ["south", "blue"]] },
              { "op": "Gte", "field": "period", "value": "2026-01" }
            ]
          },
          "groupBy": ["location", "variant"],
          "metrics": [{ "as": "quantity", "function": "Sum", "field": "quantity" }],
          "explain": true
        }
        """;

    public const string S36 = """
        {
          "rows": [
            { "location": "north", "variant": "red", "quantity": 1240 },
            { "location": "south", "variant": "blue", "quantity": 385 }
          ],
          "plan": {
            "access": "indexSearch",
            "index": "by_group_period_quantity",
            "covering": true,
            "sorted": true,
            "warning": null,
            "summary": "This aggregate reads only the index, which holds every field it uses."
          }
        }
        """;
}
