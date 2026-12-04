# Quickstart

Go from zero to a queried collection in about two minutes. Every request below works against the hosted platform at `https://terrascale.tech` or against a local `terrascale` binary.

## 1. Pick a target

::: code-group

```sh [Hosted]
export TS_URL=https://terrascale.tech
```

```sh [Local binary]
export TS_DATA_DIR=./terrascale-data
export TS_PORT=8080
./terrascale
export TS_URL=http://127.0.0.1:8080
```

:::

The local binary is the same single process that runs `terrascale.tech`. It stores everything under `TS_DATA_DIR` and listens on `TS_PORT` (default `8080`). See [Architecture](/architecture#configuration) for every setting.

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

Registering also signs you in. Later sessions use `POST /auth/login` with `email` and `password`. Keep the token for the next steps:

```sh
export TS_TOKEN=ts_sess_...
```

Browsers receive the same token in the HTTP-only `ts_session` cookie, so the web console at `https://terrascale.tech/app` needs no extra setup.

## 3. Create a project and an API key

Project, database, collection, field and bucket names are snake_case, matching `^[a-z][a-z0-9_]{0,62}$`. Creating projects and API keys needs the session token.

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

The `secret` is shown once. Use it as a Bearer token from your servers; it can only reach this project.

```sh
export TS_KEY=ts_key_...
```

## 4. Create a database and a collection

```sh
curl -s -X POST $TS_URL/projects/$TS_PROJECT/databases \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -d '{"name":"main"}'

curl -s -X POST $TS_URL/projects/$TS_PROJECT/databases/main/collections \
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

```sh
curl -s -X POST $TS_URL/projects/$TS_PROJECT/databases/main/collections/posts/documents \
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

Pass your own `id` in the body (or use `PUT .../documents/{id}`) to control identifiers. IDs match `^[a-zA-Z0-9_-]{1,128}$`.

## 6. Query

```sh
curl -s -X POST $TS_URL/projects/$TS_PROJECT/databases/main/collections/posts/query \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -d '{
    "where": { "op": "And", "children": [
      { "op": "Eq", "field": "published", "value": true },
      { "op": "Gte", "field": "views", "value": 10 }
    ]},
    "sort": [{ "field": "views", "direction": "Desc" }],
    "limit": 20
  }'
```

```json
{
  "items": [
    {
      "id": "01JF...",
      "createdAt": "2026-12-03T10:00:10+00:00",
      "updatedAt": "2026-12-03T10:00:10+00:00",
      "data": { "title": "Hello TerraScale", "views": 42, "published": true, "tags": ["intro"] }
    }
  ],
  "total": 1,
  "limit": 20,
  "offset": 0
}
```

## 7. Watch changes live

Open a second terminal and stream the collection over Server-Sent Events, then insert another document:

```sh
curl -N "$TS_URL/projects/$TS_PROJECT/databases/main/collections/posts/events" \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Accept: text/event-stream'
```

```
: subscribed

event: insert
id: 2:1733220000000456
data: {"seq":2,"hlc":1733220000000456,"opId":"01JF...","originNode":"local-1","eventType":"insert","database":"main","collection":"posts","documentId":"01JF...","document":{"title":"Second post","views":0},"timestamp":"2026-12-03T10:01:00+00:00"}
```

## Next steps

- Model relations, constraints and foreign keys in [Data Model](/data-model).
- Learn filters, includes, aggregations, search and transactions in [Querying](/querying).
- Use typed clients: [.NET SDK](/sdk-dotnet) or [TypeScript SDK](/sdk-typescript).
- React to changes with [Realtime](/realtime) and [Webhooks](/webhooks).
- Back up, restore and tier databases in [Operations](/operations).
- Compare plans (Free $0, Pro $29/mo, Scale $99/mo) in [Auth & Billing](/auth-and-billing#plans).
- Explore every endpoint live at `https://terrascale.tech/api/docs`.
