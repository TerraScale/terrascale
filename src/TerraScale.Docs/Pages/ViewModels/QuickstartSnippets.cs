using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static class QuickstartSnippets
{
    public const string S01 = """
        curl -s $TS_URL/health
        """;

    public const string S02 = """
        { "status": "ok", "region": "local", "node": "local-1" }
        """;

    public const string S03 = """
        curl -s -X POST $TS_URL/auth/register \
          -H 'Content-Type: application/json' \
          -d '{"email":"ada@example.com","password":"correct-horse-battery","name":"Ada"}'
        """;

    public const string S04 = """
        {
          "token": "ts_sess_...",
          "user": {
            "id": "01JF...",
            "email": "ada@example.com",
            "name": "Ada",
            "createdAt": "2026-12-03T10:00:00+00:00",
            "emailVerified": false
          }
        }
        """;

    public const string S05 = """
        export TS_TOKEN=ts_sess_...
        """;

    public const string S06 = """
        curl -s -X POST $TS_URL/projects \
          -H "Authorization: Bearer $TS_TOKEN" \
          -H 'Content-Type: application/json' \
          -d '{"name":"blog"}'
        """;

    public const string S07 = """
        { "id": "01JFPROJ...", "name": "blog", "ownerId": "01JF...", "createdAt": "2026-12-03T10:00:05+00:00" }
        """;

    public const string S08 = """
        export TS_PROJECT=01JFPROJ...

        curl -s -X POST $TS_URL/projects/$TS_PROJECT/keys \
          -H "Authorization: Bearer $TS_TOKEN" \
          -H 'Content-Type: application/json' \
          -d '{"name":"backend"}'
        """;

    public const string S09 = """
        {
          "key": {
            "id": "01JFKEY...",
            "projectId": "01JFPROJ...",
            "name": "backend",
            "prefix": "ts_key_3f9a1c2",
            "createdAt": "2026-12-03T10:00:06+00:00"
          },
          "secret": "ts_key_..."
        }
        """;

    public const string S10 = """
        export TS_KEY=ts_key_...
        """;

    public const string S11 = """
        curl -s -X POST $TS_URL/databases \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"name":"main"}'

        curl -s -X POST $TS_URL/databases/main/collections \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "name": "posts",
            "mode": "Hybrid",
            "fields": [
              { "name": "title", "type": "Text", "required": true, "searchable": true },
              { "name": "views", "type": "Whole", "defaultValue": "0" },
              { "name": "published", "type": "Bool" }
            ]
          }'
        """;

    public const string S12 = """
        curl -s -X POST $TS_URL/databases/main/collections/posts/documents \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"title":"Hello TerraScale","views":42,"published":true,"tags":["intro"]}'
        """;

    public const string S13 = """
        {
          "id": "01JF...",
          "createdAt": "2026-12-03T10:00:10+00:00",
          "updatedAt": "2026-12-03T10:00:10+00:00",
          "data": { "title": "Hello TerraScale", "views": 42, "published": true, "tags": ["intro"] }
        }
        """;

    public const string S14 = """
        curl -s -X POST $TS_URL/databases/main/collections/posts/bulk/insert \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"documents":[
            {"title":"Shorthand filters","views":12,"published":true},
            {"id":"live-queries","title":"Live queries","views":7,"published":true},
            {"title":"Draft notes","views":0,"published":false}
          ]}'
        """;

    public const string S15 = """
        {
          "items": [
            { "id": "01JF...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Shorthand filters", "views": 12, "published": true } },
            { "id": "live-queries", "createdAt": "...", "updatedAt": "...", "data": { "title": "Live queries", "views": 7, "published": true } },
            { "id": "01JF...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Draft notes", "views": 0, "published": false } }
          ],
          "count": 3
        }
        """;

    public const string S16 = """
        curl -s -G $TS_URL/databases/main/collections/posts/documents \
          -H "Authorization: Bearer $TS_KEY" \
          --data-urlencode 'where={"published":true,"views":{"$gte":10}}' \
          --data-urlencode 'sort=-views,title' \
          --data-urlencode 'select=title,views' \
          --data-urlencode 'limit=20'
        """;

    public const string S17 = """
        {
          "items": [
            { "id": "01JF...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Hello TerraScale", "views": 42 } },
            { "id": "01JF...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Shorthand filters", "views": 12 } }
          ],
          "total": 2,
          "limit": 20,
          "offset": 0
        }
        """;

    public const string S18 = """
        curl -s -G $TS_URL/databases/main/collections/posts/count \
          -H "Authorization: Bearer $TS_KEY" \
          --data-urlencode 'where={"published":true}'
        """;

    public const string S19 = """
        { "count": 3 }
        """;

    public const string S20 = """
        curl -s "$TS_URL/databases/main/collections/posts/documents/live-queries?select=title" \
          -H "Authorization: Bearer $TS_KEY"
        """;

    public const string S21 = """
        curl -s -X POST $TS_URL/databases/main/collections/posts/query \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "where": { "published": true, "$or": [{ "views": { "$gte": 40 } }, { "title": { "$startsWith": "Live" } }] },
            "sort": ["-views"],
            "limit": 20,
            "includeTotal": false
          }'
        """;

    public const string S22 = """
        curl -N -X POST $TS_URL/databases/main/live \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"queries":{"top":{"collection":"posts","where":{"published":true},"sort":["-views"],"limit":10,"total":true}}}'
        """;

    public const string S23 = """
        event: live
        id: local-1:0:4
        data: {"w":{"e":0,"n":"local-1","s":4,"vv":{"local-1":4}},"q":{"top":{"d":"kq3Vf0xR2aE","reset":true,"total":3,"put":[{"id":"01JF...","h":"Zx81mQ0t4hA","createdAt":"...","updatedAt":"...","data":{"title":"Hello TerraScale","views":42,"published":true,"tags":["intro"]}}]}}}
        """;

    public const string S24 = """
        curl -s -X PATCH $TS_URL/databases/main/collections/posts/documents/live-queries \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"views":99}'
        """;

    public const string S25 = """
        event: live
        id: local-1:0:5
        data: {"w":{"e":0,"n":"local-1","s":5,"vv":{"local-1":5}},"q":{"top":{"d":"P0b7uN2cQ4w","total":3,"chg":[["live-queries","b8Hq2LmR0sY",[["=",["updatedAt"],"2026-12-03T10:02:00+00:00"],["=",["data","views"],99]]]],"mv":[["live-queries",null]]}}}
        """;

    public const string S26 = """
        curl -N $TS_URL/databases/main/collections/posts/events \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Accept: text/event-stream'
        """;

    public const string S27 = """
        curl -s $TS_URL/openapi.json -o terrascale-openapi.json
        """;

    public static readonly DocsCodeTab[] Group01 =
    [
        new("Hosted", "Shell", """
            export TS_URL=https://terrascale.tech
            """),
        new("Docker", "Shell", """
            docker build -t terrascale .
            docker run -d --name terrascale -p 8080:8080 -e TS_LOCAL_DEV=true -v terrascale-data:/data terrascale
            export TS_URL=http://127.0.0.1:8080
            """),
        new("Local binary", "Shell", """
            dotnet publish src/TerraScale.Server/TerraScale.Server.csproj -c Release -o ./out
            export TS_DATA_DIR=./terrascale-data
            export TS_PORT=8080
            export TS_LOCAL_DEV=true
            ./out/terrascale &
            export TS_URL=http://127.0.0.1:8080
            """),
    ];
}
