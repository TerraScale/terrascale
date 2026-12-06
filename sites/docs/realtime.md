# Realtime

TerraScale streams data over Server-Sent Events in two ways:

| | TerraScale Live (`ts-live/1`) | Raw change streams |
| --- | --- | --- |
| You subscribe to | The *result* of up to 16 queries, documents, searches and aggregates | Every insert, update and delete |
| You receive | The full result once, then minimal diffs whenever it changes | One event per committed write |
| Typical use | Reactive UIs, dashboards, server-rendered live lists, counters | Audit logs, ETL, cache invalidation, sync jobs |
| Resume | Result digest plus row hashes: only what changed is resent | `Last-Event-ID` or `afterSeq` replay from the op log |
| Routes | `.../live` | `.../events` |

Use Live whenever a screen shows query results. Use the change streams when you need every individual write.

## TerraScale Live

Live keeps query results current. The server evaluates every query of a stream in one database snapshot, sends the rows, and from then on sends only the difference to the previous result: rows that left, rows that entered, the fields that changed, and the smallest set of moves that fixes the order.

### Endpoints

| Method | Route | Input |
| --- | --- | --- |
| `POST` | `/databases/{database}/live` | JSON [request body](#request-body) |
| `GET` | `/databases/{database}/live` | `q=<URL-encoded request body>`, or one query as [query parameters](#query-string-form) with `collection=` |
| `GET` | `/databases/{database}/collections/{collection}/live` | One query on this collection as [query parameters](#query-string-form) |

These short routes infer the project from the API key. Each has a project-scoped twin under `/projects/{projectId}/databases/{database}/...` for user sessions and OAuth tokens; see [Routes and credentials](/data-model#routes-and-credentials). Live needs the `read` scope.

All three routes accept `format=json` (default) or `format=datastar`, and `signal=<name>` with Datastar; see [Datastar](#datastar). `GET /discovery` advertises the protocol:

```json
{
  "capabilities": {
    "live": {
      "enabled": true,
      "protocol": "ts-live/1",
      "maxQueriesPerStream": 16,
      "maxRowsPerQuery": 500,
      "formats": ["json", "datastar"],
      "consistency": "database-snapshot"
    }
  }
}
```

### Request body

```json
{
  "queries": {
    "open": {
      "collection": "tickets",
      "where": { "status": "open", "priority": { "$in": ["high", "urgent"] } },
      "sort": ["-createdAt"],
      "include": ["assignee"],
      "select": ["title", "priority", "assignee_id"],
      "limit": 50,
      "total": true
    },
    "ticket": { "collection": "tickets", "id": "t_42", "include": ["comments"] },
    "hits": { "collection": "tickets", "search": "printer jam", "limit": 20 },
    "byStatus": {
      "collection": "tickets",
      "aggregate": { "groupBy": ["status"], "metrics": [{ "as": "n", "function": "Count" }] }
    }
  }
}
```

`queries` maps an alias to a query. Aliases are 1 to 64 letters, digits, `_` or `-`, and every frame reports changes per alias. A stream holds 1 to 16 queries.

| Property | Notes |
| --- | --- |
| `collection` | Required |
| `where` | [Shorthand](/querying#shorthand-filters) or canonical filter |
| `sort` | `["-createdAt", "title"]` strings or `SortSpec` objects |
| `include` | `["author"]` strings or `IncludeSpec` objects. Live includes nest up to 2 levels and return at most 50 related documents per parent |
| `select` | Fields to return, as in [Field projection](/querying#field-projection) |
| `limit` | `1` to `500`, default `50` |
| `total` | `true` adds the full match count as `total`. `includeTotal` is accepted as an alias. Default `false` |
| `id` | Watch one document instead of a list |
| `search` | Full-text search: a string, or `{ "query", "where", "include", "select", "limit" }` |
| `aggregate` | `{ "where", "groupBy", "metrics" }`, as in [Aggregations](/querying#aggregations). `metrics` defaults to a `count` |

A query sets at most one of `id`, `search` and `aggregate`. `where` goes either on the query or inside `search` / `aggregate`, not both. Live results have no `offset` or `cursor`; raise `limit` instead.

#### Query kinds

| Kind | Set | Result |
| --- | --- | --- |
| List | neither `id`, `search` nor `aggregate` | Ordered rows, optional `total` |
| Document | `id` | Zero or one row |
| Search | `search` | Rows ordered by BM25 relevance |
| Aggregate | `aggregate` | `agg` rows, replaced whole when they change |

### Wire format

Each update is one `live` event. Its `id` is `{node}:{epoch}:{seq}`, and `data` is a frame:

```
event: live
id: eu-1:0:1842
data: {"w":{"e":0,"n":"eu-1","s":1842,"vv":{"eu-1":1842,"us-1":977}},"q":{"open":{"d":"P0b7uN2cQ4w","total":13,"rm":["t_17"],"put":[{"id":"t_51","h":"c2VmY2xvdWQ","createdAt":"2026-12-03T10:04:00+00:00","updatedAt":"2026-12-03T10:04:00+00:00","data":{"title":"VPN down","priority":"urgent"}}],"chg":[["t_42","b8Hq2LmR0sY",[["=",["updatedAt"],"2026-12-03T10:04:01+00:00"],["=",["data","priority"],"urgent"],["-",["data","eta"]]]]],"mv":[["t_51",null],["t_42","t_51"]]}}}
```

The first frame always arrives, even when every result is empty. After that a frame is sent only when at least one result changed, and it lists only the aliases that changed.

`w` is the watermark of the snapshot the frame was computed from:

| Key | Meaning |
| --- | --- |
| `e` | Restore epoch. Increments when the database is restored from a backup |
| `n` | Node that evaluated the queries |
| `s` | That node's op log sequence at the snapshot |
| `vv` | Version vector: the highest sequence applied from each origin node. A write whose `X-TerraScale-Bookmark` origin and sequence are covered by `vv` is visible in this frame |

Each `q.<alias>` entry is a delta:

| Key | Meaning |
| --- | --- |
| `d` | Digest of the new result. Keep it to [resume](#resume) |
| `reset` | `true` when `put` is the complete result in order: replace everything you hold for this alias |
| `total` | Full match count, when the query asked for `total` |
| `rm` | Ids that left the result |
| `put` | Full rows that entered the result: `{ id, h, createdAt, updatedAt, data }`. `h` is the row hash |
| `chg` | `[id, h, ops]` for rows that stayed but changed, with the new row hash and the field ops |
| `mv` | `[id, afterId]` placements. `afterId` is `null` for the first position |
| `agg` | The complete aggregate rows, for aggregate queries |

Apply a delta in this order:

1. If `reset` is `true`, replace the rows with `put` (in order) and `agg`, then stop.
2. Remove every id in `rm`.
3. Add or replace every row in `put`.
4. For each `chg` entry, apply its ops to the row and store `h` as its new hash.
5. Apply `mv` entries in order: place `id` directly after `afterId`, or first when `afterId` is `null`. Rows not mentioned keep their relative order.
6. Replace `total` when present, and store `d`.

Every newly entered row also appears in `mv` with its position. Moves are minimal: the server keeps the longest run of rows whose relative order did not change (a longest increasing subsequence) and only emits placements for the rest. Moving one row to the top of a 500-row list is a single `mv` entry.

#### Field ops

`chg` ops are lossless: applying them to the previous row yields exactly the new row.

| Op | Meaning |
| --- | --- |
| `["=", path, value]` | Set the value at `path`. Objects are diffed key by key, so a nested change sends only the changed leaf |
| `["-", path]` | Remove the key at `path`. This is different from setting it to `null` |

`path` is an array of keys rooted at `data`, `createdAt` or `updatedAt`, such as `["data", "meta", "source"]`, so keys containing dots are never ambiguous. Arrays and scalars are replaced whole.

#### Lifecycle events

| `event` | `data` | Meaning |
| --- | --- | --- |
| `error` | `{ "q": "open", "code", "message", "retryable" }` | One query failed. The stream and every other query keep running, and the query recovers with a new `live` delta once the cause is fixed |
| `revoked` | `{ "reason": "api_key_revoked" }` or `"session_revoked"` | Credentials were revoked, rotated or lost access. The stream ends; do not reconnect with them |
| `closed` | `{ "reason": "database_deleted" }`, `"project_deleted"` or `"quota_exceeded"` | The database or project is gone, or the monthly request quota is used up. The stream ends |
| `shutdown` | `{ "reason": "server_shutting_down" }` with `retry: 5000` | The node is stopping. Reconnect with [resume](#resume), ideally to another node |

Per-query `error` codes are `invalid_spec`, `invalid_query`, `collection_not_found`, `limit_exceeded` and `storage_failure` (the only retryable one). A `: heartbeat` comment arrives every 20 seconds.

### Resume

To reconnect without downloading unchanged results, send the last digest per alias, and for row queries the row hashes you hold:

```json
{
  "queries": { "open": { "collection": "tickets", "where": { "status": "open" }, "sort": ["-createdAt"], "limit": 50 } },
  "resume": {
    "open": { "d": "P0b7uN2cQ4w", "rows": { "t_51": "c2VmY2xvdWQ", "t_42": "b8Hq2LmR0sY" } }
  }
}
```

| Server state | First frame for that alias |
| --- | --- |
| Result digest equals `d` | Nothing: the alias is omitted from the first frame |
| Changed, `rows` sent | A delta: `rm` for ids you hold that left, `put` only for rows that are new or whose hash changed, and `mv` with every row's position |
| Changed, no `rows` (or an aggregate) | `reset: true` with the complete result |

Every `resume` key must match an alias in `queries` (`400 validation_error` otherwise), and `rows` lists at most 500 entries. Both SDKs resume automatically.

### Consistency and change tracking

- **Single snapshot.** All queries of a stream that change together are evaluated in one SQLite read transaction, so related results (a list and its count, a document and its comments) never disagree. `w` names that snapshot.
- **Shared evaluation.** Identical queries from different streams on a node are evaluated once and fanned out.
- **Adaptive coalescing.** Writes mark affected queries dirty; the node re-evaluates them in batches paced between 10 ms and 2 seconds, at about four times the recent evaluation cost. A burst of writes becomes one frame with the net change.
- **Dependency tracking.** A query is re-evaluated when any collection it reads changes: its own collection, collections reached through `include` and relation filters, and parent collections whose deletes cascade or set null into it through a `Ref` field's `onDelete`.
- **Schema changes.** Creating or dropping collections, fields or relations re-resolves dependencies and re-evaluates every query, so a query that failed with `collection_not_found` recovers when the collection is created.
- **Restores.** Restoring a backup re-evaluates every query; the new restore epoch shows in `w.e` and results arrive as normal deltas.
- **Bounded memory.** One stream holds at most 5000 rows and 4 MiB of results across its queries. A query that would exceed that fails with `limit_exceeded` while the rest continue. A client that cannot accept a frame within 30 seconds is disconnected and should resume.

Live streams count toward the same subscriber limits as change streams. Each frame is metered as one request in [usage](/auth-and-billing#quotas) and analytics.

### Query string form

`GET` routes describe one query with query parameters instead of a body:

| Parameter | Notes |
| --- | --- |
| `collection` | Required on `/databases/{database}/live`; taken from the path on the collection route |
| `where`, `sort`, `include`, `select`, `limit` | As on [`GET .../documents`](/querying#list-documents), with `limit` up to 500 |
| `total` or `includeTotal` | `true` to add `total` |
| `id` | Watch one document |
| `search` | Full-text query text |
| `mode` | `list`, `document`, `aggregate` or `search`. Inferred from `id` or `search` when omitted |
| `groupBy`, `metrics` | With `mode=aggregate`: comma-separated fields, and a JSON array of metrics |
| `alias` | Alias in the frames. Defaults to the `signal` name without its `_`, or the collection name |
| `q` | The whole [request body](#request-body) as URL-encoded JSON, up to 65536 characters. Replaces the other parameters |

```sh
curl -N -G "$TS_URL/databases/main/collections/tickets/live" \
  -H "Authorization: Bearer $TS_KEY" \
  --data-urlencode 'where={"status":"open"}' \
  --data-urlencode 'sort=-createdAt' \
  --data-urlencode 'limit=25' \
  --data-urlencode 'total=true'
```

### Open errors

These are returned as normal JSON errors before the stream starts:

| Status | `code` | Cause |
| --- | --- | --- |
| `400` | `validation_error` | Bad body, alias, limit, mode, `format`, or a list query with `format=datastar` |
| `401`, `403`, `404` | `unauthorized`, `forbidden`, `insufficient_scope`, `api_key_required`, `database_not_found` | Same rules as every other route |
| `503` | `realtime_capacity_exceeded` | A subscriber limit is full. Retry after 5 seconds |
| `503` | `live_capacity_exceeded` | The node's shared query limit is full. Retry after 5 seconds |
| `503` | `feature_unavailable` | Live is disabled on this node |

### SDKs

- TypeScript: [`db.live()` and `collection.live()`](/sdk-typescript#live-queries) return reactive handles with optimistic mutations, plus `@terrascale/sdk/signals` and `@terrascale/sdk/react`.
- .NET: [`db.Live()`](/sdk-dotnet#live-queries) returns a `LiveClient` whose `LiveQuery<T>` exposes `Current`, `Changed` and an exhaustive `LiveChange<T>` stream, plus optimistic writes.

## Datastar

[Datastar](https://data-star.dev) applies server-sent `datastar-patch-elements` and `datastar-patch-signals` events to the page. Live fits it in two ways.

### Server-rendered live lists

For lists, keep rendering on your server. A backend endpoint opens a Live query with the [.NET SDK](/sdk-dotnet#live-queries), renders each row with a Razor component, and turns every `LiveChange` into the smallest DOM patch. Signals that only the page reads, such as counts and status, use a `_` prefix so Datastar never sends them back with requests. This is how the TerraScale console Explorer streams documents.

| Live change | Datastar patch |
| --- | --- |
| `LiveReset` | Render the whole list, mode `outer` on the list element |
| `RowInserted` with `AfterId` | Render the row, mode `after` on `#row-{AfterId}` |
| `RowInserted` without `AfterId` | Render the row, mode `prepend` into the list element |
| `RowUpdated` | Render the row, mode `outer` on `#row-{Id}` |
| `RowRemoved` | `remove` on `#row-{Id}` |
| `RowMoved` | `remove` `#row-{Id}`, then insert it like `RowInserted` |
| `Total`, status | `patch-signals` with `_`-prefixed signals |

```csharp
using TerraScale.Endpoints.Datastar;
using TerraScale.Sdk;

static async Task StreamOpenTicketsAsync(DatastarWriter writer, DatabaseClient db, CancellationToken ct)
{
    await using var live = db.Live();
    using var open = live.Query<Ticket>("open", "tickets", q => q
        .Where(Filter.Eq("status", "open"))
        .SortByDesc("createdAt")
        .Limit(50)
        .Total());

    await foreach (var change in open.ChangesAsync(ct))
    {
        switch (change)
        {
            case LiveReset<Ticket> reset:
            {
                var id = EventId(reset.Result.Watermark);
                await writer.PatchComponentAsync<TicketList>(List(reset.Result.Items), "#tickets", DatastarPatchMode.Outer, id, ct);
                await writer.PatchSignalsAsync($$"""{"_openTotal":{{reset.Result.Total ?? 0}}}""", false, id, ct);
                break;
            }
            case LiveDelta<Ticket> delta:
            {
                var id = EventId(delta.Watermark);
                foreach (var op in delta.Ops)
                {
                    switch (op)
                    {
                        case RowInserted<Ticket> inserted:
                            await PlaceAsync(writer, inserted.Row, inserted.AfterId, id, ct);
                            break;
                        case RowUpdated<Ticket> updated:
                            await writer.PatchComponentAsync<TicketRow>(Row(updated.Row), $"#row-{updated.Id}", DatastarPatchMode.Outer, id, ct);
                            break;
                        case RowRemoved removed:
                            await writer.RemoveElementsAsync($"#row-{removed.Id}", id, ct);
                            break;
                        case RowMoved moved when open.Current.ById.TryGetValue(moved.Id, out var row):
                            await writer.RemoveElementsAsync($"#row-{moved.Id}", id, ct);
                            await PlaceAsync(writer, row, moved.AfterId, id, ct);
                            break;
                    }
                }
                await writer.PatchSignalsAsync($$"""{"_openTotal":{{delta.Total ?? 0}}}""", false, id, ct);
                break;
            }
            case LiveFailed { Error.Retryable: false }:
                return;
            case LiveFailed:
                break;
        }
    }

    static ValueTask PlaceAsync(DatastarWriter writer, TypedDocument<Ticket> row, string? afterId, string id, CancellationToken ct) =>
        afterId is { } anchor
            ? writer.PatchComponentAsync<TicketRow>(Row(row), $"#row-{anchor}", DatastarPatchMode.After, id, ct)
            : writer.PatchComponentAsync<TicketRow>(Row(row), "#tickets", DatastarPatchMode.Prepend, id, ct);

    static string EventId(LiveWatermark? w) => w is null ? "" : $"{w.Node}:{w.Epoch}:{w.Seq}";
}
```

`List` and `Row` build the component parameter dictionaries. Every `DatastarWriter` method has an overload that takes the SSE `eventId`, so each patch carries the watermark of the snapshot it came from. If a delta names an anchor row the page does not have, re-render the whole list instead of patching. On the page, one attribute opens the stream and the `_` signal shows the count:

```html
<section data-init="@get('/tickets/live', {requestCancellation: 'cleanup', retry: 'error'})">
  <h2>Open tickets <span data-text="$_openTotal"></span></h2>
  <ul id="tickets"></ul>
</section>
```

### Signals straight from the API

For scalars, single documents and aggregates, add `format=datastar` and Live emits Datastar signal patches directly, with no backend code:

```
GET /projects/{projectId}/databases/main/collections/tickets/live?mode=aggregate&where={"status":"open"}&format=datastar&signal=_openCount
```

```
event: datastar-patch-signals
id: eu-1:0:1842
data: signals {"_openCount":{"count":12}}
```

| Query kind | Signal value |
| --- | --- |
| Aggregate without `groupBy` | The single row, such as `{ "count": 12 }`, or `null` when there is none |
| Aggregate with `groupBy` | The array of rows |
| Document (`id`) | `{ id, createdAt, updatedAt, data }` on the first frame, then a merge patch of only the changed fields; removed keys are sent as `null`, and the whole signal is `null` while the document does not exist |

- Signal names start with `_` (one is added when missing) and may be dot-separated paths such as `_stats.open`. With one query, `signal` names it; with several (`q=` or a POST body), each alias becomes `_alias`. Two queries cannot map to the same or overlapping signals.
- A failing query sets `<signal>` to `null` and `<signal>Error` to `{ code, message, retryable }`; recovery sets `<signal>Error` back to `null`.
- List and search queries are rejected with `400 validation_error`: render those with the server-side pattern above. `resume` is not supported with `format=datastar`.

```html
<div data-init="@get('/projects/01JFPROJ.../databases/main/collections/tickets/live?mode=aggregate&format=datastar&signal=_openCount&where=%7B%22status%22%3A%22open%22%7D')">
  Open tickets: <span data-text="$_openCount?.count ?? '…'"></span>
</div>
```

The browser must be allowed to read the stream: a page served by TerraScale itself can use the signed-in user's `ts_session` cookie on the project-scoped route, while any other app should relay the stream through its backend. Never put a project API key in a browser.

## Raw change streams

Every collection, database and project also streams its individual changes. Inserts, updates and deletes from any region arrive in commit order, and a reconnecting client resumes exactly where it left off.

### Streams

| Route | Delivers | Resume |
| --- | --- | --- |
| `GET /databases/{database}/collections/{collection}/events` | Changes to one collection | `Last-Event-ID` or `afterSeq` |
| `GET /databases/{database}/events` | Changes to every collection in one database | `Last-Event-ID` or `afterSeq` |
| `GET /events` | Changes to every database in the project | Live only |

Each route also exists under `/projects/{projectId}`, such as `GET /projects/{projectId}/events`, for user sessions.

```
GET /databases/{database}/collections/{collection}/events
Accept: text/event-stream
Authorization: Bearer ts_key_...
```

```sh
curl -N "$TS_URL/databases/main/collections/posts/events?afterSeq=0" \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Accept: text/event-stream'
```

Every stream needs the `read` scope. Each payload carries `database` and `collection`, so a database or project stream can route events without opening one connection per collection.

### Cursors

Collection and database streams replay from the database op log:

| Cursor | Behaviour |
| --- | --- |
| none | Live changes only, from the moment you connect |
| `?afterSeq={seq}` | Replay every change after `seq` from the op log, then stream live |
| `Last-Event-ID: {seq}:{hlc}` | Resume after the last event you received. Takes precedence over `afterSeq` |
| `Last-Event-ID: {nodeId}:{restoreEpoch}:{seq}:{hlc}` | Same, with the `v2` id format. Resuming on a different node replays by HLC instead of sequence |

The project stream ignores cursors and starts live. Re-query, or open per-database streams, when you need replay.

### Filters

All three streams accept the same query filters:

| Query | Effect |
| --- | --- |
| `?events=insert,update` | Only these event types. Allowed values are `insert`, `update` and `delete` |
| `?documentId={id}` | Only changes to this document id |

```sh
curl -N "$TS_URL/databases/main/events?events=update,delete&documentId=01JFPOST..." \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Accept: text/event-stream'
```

Filters apply to replayed and live events alike. An unknown event type returns `400 invalid_events`, a malformed id `400 invalid_document_id`.

### Change event format

```
: subscribed

event: insert
id: 43:1733220000000123
retry: 1000
data: {"seq":43,"hlc":1733220000000123,"opId":"01JF...","originNode":"eu-1","eventType":"insert","database":"main","collection":"posts","documentId":"01JFPOST...","document":{"title":"Hello TerraScale","views":0},"timestamp":"2026-12-03T10:00:10+00:00"}

: heartbeat
```

| Field | Meaning |
| --- | --- |
| `id` | `{seq}:{hlc}`, or `{nodeId}:{restoreEpoch}:{seq}:{hlc}` with `TS_REALTIME_EVENT_ID_FORMAT=v2`. Send it back as `Last-Event-ID` to resume |
| `event` | `insert`, `update` or `delete`, or one of the stream-ending events below |
| `seq` | Per-database op log sequence |
| `hlc` | 64-bit hybrid logical clock. It can exceed `Number.MAX_SAFE_INTEGER`, so the TypeScript SDK exposes it as an exact string |
| `originNode` | Node that accepted the write |
| `document` | The document's `data` object for `insert` and `update`. Omitted for `delete` |

The first event of a stream carries `retry: 1000`, the browser reconnect delay. A `: heartbeat` comment is sent every `TS_REALTIME_HEARTBEAT_SECONDS` (default 15) to keep proxies from closing idle streams. `GET /discovery` reports the active id format as `capabilities.realtime.eventIdFormat`.

### Stream endings

The server ends a change stream with exactly one terminal event, then closes it. Every terminal payload has `reason` and `lastEventId`.

| `event` | `reason` | What to do |
| --- | --- | --- |
| `overflow` | `buffer_full` | More than `TS_REALTIME_SUBSCRIBER_BUFFER` (default 256) events queued for this client. Reconnect with `Last-Event-ID` |
| `overflow` | `catchup_limit` | More than `TS_REALTIME_MAX_CATCHUP` (default 1000) events to replay. Reconnect with `lastEventId` to continue, or re-query |
| `overflow` | `catchup_unavailable` | The op log could not be read for replay. Re-query the collection |
| `overflow` | `restore_epoch_changed` | The database was restored since your cursor. Re-query, then stream without a cursor |
| `shutdown` | `server_shutting_down` | The node is stopping. The event carries `retry: 5000`; reconnect with `Last-Event-ID`, ideally to another node |
| `revoked` | `credentials_revoked`, `api_key_revoked` | The key was revoked or rotated, the session ended, or access was lost. Do not reconnect with the same credentials |
| `closed` | `project_deleted`, `database_deleted` | The project or database is gone. Do not reconnect |

```
event: shutdown
retry: 5000
data: {"reason":"server_shutting_down","lastEventId":"43:1733220000000123"}
```

### Credential revocation

Open streams, Live included, are re-authorized every `TS_REALTIME_REAUTH_SECONDS` (default 60; `TS_LIVE_REAUTH_SECONDS` for Live) and immediately when a session is revoked. Revoking an API key ends its streams at once with `revoked`. A transient auth lookup failure does not end a stream; only `401`, `403` and `404` outcomes do.

### Errors

| Status | `code` | Cause |
| --- | --- | --- |
| `400` | `invalid_cursor` | `Last-Event-ID` or `afterSeq` is malformed |
| `400` | `invalid_events`, `invalid_document_id` | Bad `events` or `documentId` filter |
| `401`, `403`, `404` | `unauthorized`, `forbidden`, `insufficient_scope`, `api_key_required`, `collection_not_found` | Same rules as every other route |
| `503` | `realtime_capacity_exceeded` | A subscriber limit is full: `TS_REALTIME_MAX_SUBSCRIBERS` per node (default 10000), `TS_REALTIME_MAX_PER_PROJECT` (500) or `TS_REALTIME_MAX_PER_CALLER` (50). Live streams count too. Retry after 5 seconds |
| `503` | `feature_unavailable` | Realtime is not enabled on this node |

### Client behaviour

Both SDKs implement the same reconnect loop for change streams:

- Resume with `Last-Event-ID`, accepting both `{seq}:{hlc}` and `{nodeId}:{restoreEpoch}:{seq}:{hlc}` ids.
- Back off exponentially between reconnects, capped at 30 seconds, and retry transient failures on the first connect too.
- Run an idle watchdog (default 60 seconds, configurable). Heartbeats arrive every 15 seconds, so a silent stream means a dead or half-open TCP connection, and the SDK reconnects.
- Ignore SSE frames without a `data:` line, as the EventSource spec requires.
- Stop on `overflow`, `revoked` and `closed`; reconnect on `shutdown`.

Subscribe from code:

- TypeScript: [`collection.subscribe()`, `db.subscribe()` and `ts.projects.subscribe(projectId)`](/sdk-typescript#realtime) return async iterables.
- .NET: [`collection.SubscribeAsync()`](/sdk-dotnet#realtime) returns an outcome holding a `CollectionSubscription<T>`; [`db.SubscribeAsync()` and `client.Projects.SubscribeAsync(projectId)`](/sdk-dotnet#database-and-project-streams) return a `SubscribeChangesOutcome` holding a `ChangeSubscription`. Both expose `ReadAllAsync()` and an `End` union that says why the stream stopped.

## Configuration

| Variable | Default | Purpose |
| --- | --- | --- |
| `TS_LIVE_ENABLED` | `true` | Serve Live routes |
| `TS_LIVE_MAX_QUERIES_PER_STREAM` | `16` | Queries per stream |
| `TS_LIVE_MAX_ROWS_PER_QUERY` | `500` | Highest `limit`, and rows per resume entry |
| `TS_LIVE_MAX_INCLUDE_DEPTH` | `2` | Include nesting depth |
| `TS_LIVE_MAX_INCLUDE_PER_PARENT` | `50` | Related documents per parent |
| `TS_LIVE_MAX_AGGREGATE_ROWS` | `500` | Aggregate rows per query |
| `TS_LIVE_MAX_MATERIALIZED_ROWS_PER_STREAM` | `5000` | Rows held per stream |
| `TS_LIVE_MAX_RETAINED_BYTES_PER_STREAM` | `4194304` | Result bytes held per stream |
| `TS_LIVE_MAX_SHARED_QUERIES_PER_DATABASE` | `1000` | Distinct live queries per database |
| `TS_LIVE_MAX_SHARED_QUERIES_PER_NODE` | `50000` | Distinct live queries per node |
| `TS_LIVE_MIN_TICK_MS`, `TS_LIVE_MAX_TICK_MS` | `10`, `2000` | Coalescing window bounds |
| `TS_LIVE_HEARTBEAT_SECONDS` | `20` | Heartbeat comment interval |
| `TS_LIVE_REAUTH_SECONDS` | `60` | Credential re-check interval |
| `TS_LIVE_SLOW_CLIENT_FLUSH_SECONDS` | `30` | Time a client may take to accept a frame |
| `TS_LIVE_SHUTDOWN_RETRY_SECONDS` | `5` | `retry:` sent with `shutdown` |
