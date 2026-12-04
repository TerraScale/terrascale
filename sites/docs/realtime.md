# Realtime

Every collection streams its changes over Server-Sent Events. Inserts, updates and deletes from any region arrive in commit order, and a reconnecting client resumes exactly where it left off.

## Subscribe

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

| Cursor | Behaviour |
| --- | --- |
| none | Live changes only, from the moment you connect |
| `?afterSeq={seq}` | Replay every change after `seq` from the op log, then stream live |
| `Last-Event-ID: {seq}:{hlc}` | Resume after the last event you received. Takes precedence over `afterSeq` |

## Wire format

```
: subscribed

event: insert
id: 43:1733220000000123
data: {"seq":43,"hlc":1733220000000123,"opId":"01JF...","originNode":"eu-1","eventType":"insert","database":"main","collection":"posts","documentId":"01JFPOST...","document":{"title":"Hello TerraScale","views":0},"timestamp":"2026-12-03T10:00:10+00:00"}

: heartbeat
```

| Field | Meaning |
| --- | --- |
| `id` | `{seq}:{hlc}`. Send it back as `Last-Event-ID` to resume |
| `event` | `insert`, `update`, `delete` or `overflow` |
| `seq` | Per-database op log sequence |
| `hlc` | 64-bit hybrid logical clock. It can exceed `Number.MAX_SAFE_INTEGER`, so the TypeScript SDK exposes it as an exact string |
| `originNode` | Node that accepted the write |
| `document` | The document's `data` object for `insert` and `update`. Omitted for `delete` |

A `: heartbeat` comment is sent every `TS_REALTIME_HEARTBEAT_SECONDS` (default 15) to keep proxies from closing idle streams.

## Overflow

When a subscriber falls behind, the server sends one `overflow` event and closes the stream:

```
event: overflow
data: {"reason":"buffer_full","lastEventId":"43:1733220000000123"}
```

| `reason` | Cause |
| --- | --- |
| `buffer_full` | More than `TS_REALTIME_SUBSCRIBER_BUFFER` (default 256) events queued for this client |
| `catchup_limit` | More than `TS_REALTIME_MAX_CATCHUP` (default 1000) events to replay |
| `catchup_unavailable` | The op log could not be read for replay |

Reconnect with `Last-Event-ID` set to `lastEventId` to continue replaying, or re-query the collection when you need a full resync.

## Errors

| Status | `code` | Cause |
| --- | --- | --- |
| `400` | `invalid_cursor` | `Last-Event-ID` or `afterSeq` is malformed |
| `401`, `403`, `404` | `unauthorized`, `forbidden`, `collection_not_found` | Same rules as every other collection route |
| `503` | `realtime_capacity_exceeded` | `TS_REALTIME_MAX_SUBSCRIBERS` (default 10000) reached. Retry after 5 seconds |
| `503` | `feature_unavailable` | Realtime is not enabled on this node |

## SDKs

Both SDKs reconnect with `Last-Event-ID` and exponential backoff and stop on `overflow`:

- TypeScript: [`collection.subscribe()`](/sdk-typescript#realtime) returns an async iterable.
- .NET: [`SubscribeAsync()`](/sdk-dotnet#realtime) returns a `CollectionSubscription<T>` with `ReadAllAsync()`.
