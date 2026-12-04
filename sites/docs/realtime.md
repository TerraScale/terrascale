# Realtime

Every collection, database and project streams its changes over Server-Sent Events. Inserts, updates and deletes from any region arrive in commit order, and a reconnecting client resumes exactly where it left off.

## Streams

| Route | Delivers | Resume |
| --- | --- | --- |
| `GET /projects/{projectId}/databases/{database}/collections/{collection}/events` | Changes to one collection | `Last-Event-ID` or `afterSeq` |
| `GET /projects/{projectId}/databases/{database}/events` | Changes to every collection in one database | `Last-Event-ID` or `afterSeq` |
| `GET /projects/{projectId}/events` | Changes to every database in the project | Live only |

```
GET /projects/{projectId}/databases/{database}/collections/{collection}/events
Accept: text/event-stream
Authorization: Bearer ts_key_...
```

```sh
curl -N "$TS_URL/projects/$TS_PROJECT/databases/main/collections/posts/events?afterSeq=0" \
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
curl -N "$TS_URL/projects/$TS_PROJECT/databases/main/events?events=update,delete&documentId=01JFPOST..." \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Accept: text/event-stream'
```

Filters apply to replayed and live events alike. An unknown event type returns `400 invalid_events`, a malformed id `400 invalid_document_id`.

## Wire format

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

## Stream endings

The server ends a stream with exactly one terminal event, then closes it. Every terminal payload has `reason` and `lastEventId`.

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

Open streams are re-authorized every `TS_REALTIME_REAUTH_SECONDS` (default 60) and immediately when a session is revoked. Revoking an API key ends its streams at once with `revoked`. A transient auth lookup failure does not end a stream; only `401`, `403` and `404` outcomes do.

## Errors

| Status | `code` | Cause |
| --- | --- | --- |
| `400` | `invalid_cursor` | `Last-Event-ID` or `afterSeq` is malformed |
| `400` | `invalid_events`, `invalid_document_id` | Bad `events` or `documentId` filter |
| `401`, `403`, `404` | `unauthorized`, `forbidden`, `insufficient_scope`, `collection_not_found` | Same rules as every other route |
| `503` | `realtime_capacity_exceeded` | A subscriber limit is full: `TS_REALTIME_MAX_SUBSCRIBERS` per node (default 10000), `TS_REALTIME_MAX_PER_PROJECT` (500) or `TS_REALTIME_MAX_PER_CALLER` (50). Retry after 5 seconds |
| `503` | `feature_unavailable` | Realtime is not enabled on this node |

## Client behaviour

Both SDKs implement the same reconnect loop:

- Resume with `Last-Event-ID`, accepting both `{seq}:{hlc}` and `{nodeId}:{restoreEpoch}:{seq}:{hlc}` ids.
- Back off exponentially between reconnects, capped at 30 seconds, and retry transient failures on the first connect too.
- Run an idle watchdog (default 60 seconds, configurable). Heartbeats arrive every 15 seconds, so a silent stream means a dead or half-open TCP connection, and the SDK reconnects.
- Ignore SSE frames without a `data:` line, as the EventSource spec requires.
- Stop on `overflow`, `revoked` and `closed`; reconnect on `shutdown`.

Subscribe from code:

- TypeScript: [`collection.subscribe()`, `db.subscribe()` and `ts.projects.subscribe(projectId)`](/sdk-typescript#realtime) return async iterables.
- .NET: [`collection.SubscribeAsync()`](/sdk-dotnet#realtime) returns an outcome holding a `CollectionSubscription<T>`; [`db.SubscribeAsync()` and `client.Projects.SubscribeAsync(projectId)`](/sdk-dotnet#database-and-project-streams) return a `SubscribeChangesOutcome` holding a `ChangeSubscription`. Both expose `ReadAllAsync()` and an `End` union that says why the stream stopped.
