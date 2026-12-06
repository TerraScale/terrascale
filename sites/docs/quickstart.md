# Quickstart

Go from zero to a live, queried collection in about two minutes. Every request below works against the hosted platform at `https://terrascale.tech` or against your own `terrascale` server.

Once you have an API key, every data route is short: the project is inferred from the key, so you call `/databases/main/collections/posts/documents` instead of `/projects/{projectId}/databases/main/collections/posts/documents`. Both forms accept the same requests and return the same responses; see [Routes and credentials](/data-model#routes-and-credentials).

## 1. Pick a target

::: code-group

```sh [Hosted]
export TS_URL=https://terrascale.tech
```

```sh [Docker]
docker build -t terrascale .
docker run -d --name terrascale -p 8080:8080 -v terrascale-data:/data terrascale
export TS_URL=http://127.0.0.1:8080
```

```sh [Local binary]
dotnet publish src/TerraScale.Server/TerraScale.Server.csproj -c Release -o ./out
export TS_DATA_DIR=./terrascale-data
export TS_PORT=8080
./out/terrascale &
export TS_URL=http://127.0.0.1:8080
```

:::

There is no prebuilt download: you build `terrascale` from a checkout of the TerraScale repository. The **Docker** tab builds the repository `Dockerfile`, which publishes the server into a container image. The **Local binary** tab runs the same `dotnet publish` yourself (it needs the .NET 11 SDK) and starts the resulting `./out/terrascale` in the background; stop it later with `kill %1`. Both run the same single process that serves `terrascale.tech`. It stores everything under `TS_DATA_DIR` (`/data` in the container) and listens on `TS_PORT` (default `8080`). See [Getting the binary](/architecture#getting-the-binary) and [Configuration](/architecture#configuration) for every setting.

Check that it is up:

```sh
curl -s $TS_URL/health
```

```json
{ "status": "ok", "region": "local", "node": "local-1" }
```

## 2. Register and sign in

Passwords need at least 8 characters.

```sh
curl -s -X POST $TS_URL/auth/register \
  -H 'Content-Type: application/json' \
  -d '{"email":"ada@example.com","password":"correct-horse-battery","name":"Ada"}'
```

```json
{
  "token": "ts_sess_...",
  "user": {
    "id": "01JF...",
    "email": "ada@example.com",
    "name": "Ada",
    "createdAt": "2026-12-03T10:00:00+00:00"
  }
}
```

Registering also signs you in. Later sessions use `POST /auth/login` with `email` and `password`. Keep the token for the next step:

```sh
export TS_TOKEN=ts_sess_...
```

Browsers receive the same token in the HTTP-only `ts_session` cookie, so the web console at `https://terrascale.tech/app` needs no extra setup.

## 3. Create a project and an API key

Project, database, collection, field and bucket names are snake_case, matching `^[a-z][a-z0-9_]{0,62}$`. Creating projects and API keys needs the session token, so these two calls use the `/projects/...` routes.

```sh
curl -s -X POST $TS_URL/projects \
  -H "Authorization: Bearer $TS_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"name":"blog"}'
```

```json
{ "id": "01JFPROJ...", "name": "blog", "ownerId": "01JF...", "createdAt": "2026-12-03T10:00:05+00:00" }
```

```sh
export TS_PROJECT=01JFPROJ...

curl -s -X POST $TS_URL/projects/$TS_PROJECT/keys \
  -H "Authorization: Bearer $TS_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"name":"backend"}'
```

```json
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
```

The `secret` is shown once. Use it as a Bearer token from your servers; it can only reach this project. Pass `"scopes": ["read"]` or `["read","write"]`, and optionally `"expiresAt"`, to issue a narrower key; see [API keys](/auth-and-billing#api-keys).

```sh
export TS_KEY=ts_key_...
```

From here on, every request uses the key and the short routes.

## 4. Create a database and a collection

```sh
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
      { "name": "title", "type": "Text", "required": true },
      { "name": "views", "type": "Whole", "defaultValue": "0" },
      { "name": "published", "type": "Bool" }
    ]
  }'
```

`Hybrid` mode stores `title`, `views` and `published` as typed SQLite columns and keeps any extra keys as JSON. Read more in [Data Model](/data-model).

## 5. Insert documents

One document:

```sh
curl -s -X POST $TS_URL/databases/main/collections/posts/documents \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -d '{"title":"Hello TerraScale","views":42,"published":true,"tags":["intro"]}'
```

```json
{
  "id": "01JF...",
  "createdAt": "2026-12-03T10:00:10+00:00",
  "updatedAt": "2026-12-03T10:00:10+00:00",
  "data": { "title": "Hello TerraScale", "views": 42, "published": true, "tags": ["intro"] }
}
```

Up to 250 at once, atomically (every document is created or none are):

```sh
curl -s -X POST $TS_URL/databases/main/collections/posts/bulk/insert \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -d '{"documents":[
    {"title":"Shorthand filters","views":12,"published":true},
    {"id":"live-queries","title":"Live queries","views":7,"published":true},
    {"title":"Draft notes","views":0,"published":false}
  ]}'
```

```json
{
  "items": [
    { "id": "01JF...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Shorthand filters", "views": 12, "published": true } },
    { "id": "live-queries", "createdAt": "...", "updatedAt": "...", "data": { "title": "Live queries", "views": 7, "published": true } },
    { "id": "01JF...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Draft notes", "views": 0, "published": false } }
  ],
  "count": 3
}
```

Pass your own `id` in a document (or use `PUT .../documents/{id}`) to control identifiers. IDs match `^[a-zA-Z0-9_-]{1,128}$`.

## 6. Read with plain GETs

List with a shorthand `where`, a `-` prefixed `sort`, a field `select` and a `limit`. `curl -G --data-urlencode` takes care of the URL encoding:

```sh
curl -s -G $TS_URL/databases/main/collections/posts/documents \
  -H "Authorization: Bearer $TS_KEY" \
  --data-urlencode 'where={"published":true,"views":{"$gte":10}}' \
  --data-urlencode 'sort=-views,title' \
  --data-urlencode 'select=title,views' \
  --data-urlencode 'limit=20'
```

```json
{
  "items": [
    { "id": "01JF...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Hello TerraScale", "views": 42 } },
    { "id": "01JF...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Shorthand filters", "views": 12 } }
  ],
  "total": 2,
  "limit": 20,
  "offset": 0
}
```

Count matches without fetching them:

```sh
curl -s -G $TS_URL/databases/main/collections/posts/count \
  -H "Authorization: Bearer $TS_KEY" \
  --data-urlencode 'where={"published":true}'
```

```json
{ "count": 3 }
```

Fetch one document, with related documents embedded through `include` once you add [relations](/data-model#relations):

```sh
curl -s "$TS_URL/databases/main/collections/posts/documents/live-queries?select=title" \
  -H "Authorization: Bearer $TS_KEY"
```

The shorthand `where` is plain JSON: `{ "field": value }` means equals, `{ "field": { "$gte": 10 } }` applies an operator, and `$or`, `$and` and `$not` combine clauses. The full grammar, and the canonical filter AST it compiles to, is in [Querying](/querying#shorthand-filters).

## 7. Query with a JSON body

`POST .../query` takes the same shorthand in a body, which suits larger filters and nested includes:

```sh
curl -s -X POST $TS_URL/databases/main/collections/posts/query \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -d '{
    "where": { "published": true, "$or": [{ "views": { "$gte": 40 } }, { "title": { "$startsWith": "Live" } }] },
    "sort": ["-views"],
    "limit": 20,
    "includeTotal": false
  }'
```

The response is the same `QueryResponse` as the `GET`. To page through large result sets, send the returned `nextCursor` back as `cursor`; see [Pagination](/querying#pagination).

## 8. Keep a query live

TerraScale Live streams the *result* of a query, not raw change events: you get the full rows once, then only the minimal diff whenever the result changes. Open it in a second terminal:

```sh
curl -N -X POST $TS_URL/databases/main/live \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -d '{"queries":{"top":{"collection":"posts","where":{"published":true},"sort":["-views"],"limit":10,"total":true}}}'
```

```
event: live
id: local-1:0:4
data: {"w":{"e":0,"n":"local-1","s":4,"vv":{"local-1":4}},"q":{"top":{"d":"kq3Vf0xR2aE","reset":true,"total":3,"put":[{"id":"01JF...","h":"Zx81mQ0t4hA","createdAt":"...","updatedAt":"...","data":{"title":"Hello TerraScale","views":42,"published":true,"tags":["intro"]}}]}}}
```

Now bump a post's views from the first terminal:

```sh
curl -s -X PATCH $TS_URL/databases/main/collections/posts/documents/live-queries \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -d '{"views":99}'
```

The live stream sends only what changed: the new field value and the row's new position.

```
event: live
id: local-1:0:5
data: {"w":{"e":0,"n":"local-1","s":5,"vv":{"local-1":5}},"q":{"top":{"d":"P0b7uN2cQ4w","total":3,"chg":[["live-queries","b8Hq2LmR0sY",[["=",["updatedAt"],"2026-12-03T10:02:00+00:00"],["=",["data","views"],99]]]],"mv":[["live-queries",null]]}}}
```

Up to 16 queries, documents, searches and aggregates share one stream. The protocol, resume and the Datastar patterns are in [Realtime](/realtime). For an audit feed of every insert, update and delete, the raw change stream is still there:

```sh
curl -N $TS_URL/databases/main/collections/posts/events \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Accept: text/event-stream'
```

## 9. Explore the API

Every route, including both the short and the `/projects/{projectId}/...` form, is in the interactive Scalar reference at [`/api/docs`](https://terrascale.tech/api/docs). Paste your key once and call any endpoint from the browser, or copy the generated `curl`.

The machine-readable OpenAPI 3.1 document is served at `/openapi/terrascale.json`, with `/openapi.json` as an alias, for code generators and API clients:

```sh
curl -s $TS_URL/openapi.json -o terrascale-openapi.json
```

## Next steps

- Model relations, constraints and foreign keys in [Data Model](/data-model).
- Learn shorthand and canonical filters, includes, aggregations, search, bulk writes and transactions in [Querying](/querying).
- Build reactive UIs with [TerraScale Live](/realtime) and react to changes with [Webhooks](/webhooks).
- Use typed clients: [.NET SDK](/sdk-dotnet) or [TypeScript SDK](/sdk-typescript).
- Take snapshot backups, restore them and tier databases in [Operations](/operations).
- Compare plans (Free $0, Pro $29/mo, Scale $99/mo) in [Auth & Billing](/auth-and-billing#plans).
