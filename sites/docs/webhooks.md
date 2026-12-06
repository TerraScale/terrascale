# Webhooks

Webhooks push signed JSON events to your HTTPS endpoint when documents, collections, databases, files, backups, projects or billing change. Managing webhooks needs the owner's session or an API key with the `admin` scope; other keys get `403 insufficient_scope`.

## Routes

Every route below also has a short form for API keys: drop the `/projects/{projectId}` prefix, as in `POST /webhooks` or `GET /webhooks/{webhookId}/deliveries`, and the project is inferred from the key. A user session must keep the prefix; on a short route it gets `403 api_key_required`. The same short form works for the other project-level routes: `GET /events` (the project [change stream](/realtime#raw-change-streams)), `GET /analytics`, `GET /metrics/summary` and `GET /usage`. See [Routes and credentials](/data-model#routes-and-credentials).

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects/{projectId}/webhooks` | `CreateWebhookRequest` | `201` with the one-time `secret` |
| `GET` | `/projects/{projectId}/webhooks` | | `{ "webhooks": WebhookInfo[] }` |
| `GET` | `/projects/{projectId}/webhooks/{webhookId}` | | `WebhookInfo` |
| `PATCH` | `/projects/{projectId}/webhooks/{webhookId}` | Any of `url`, `events`, `enabled`, `description` | `WebhookInfo` |
| `DELETE` | `/projects/{projectId}/webhooks/{webhookId}` | | `{ "id": "...", "deleted": true }` |
| `POST` | `/projects/{projectId}/webhooks/{webhookId}/test` | | Sends a `webhook.ping` now and returns its `WebhookDeliveryInfo` |
| `POST` | `/projects/{projectId}/webhooks/{webhookId}/rotate-secret` | | `{ "id", "secret", "secretPrefix", "previousSecretExpiresAt" }` |
| `GET` | `/projects/{projectId}/webhooks/{webhookId}/deliveries?limit=50&before={deliveryId}` | | `{ "deliveries": WebhookDeliveryInfo[], "nextCursor": "..." }` |
| `POST` | `/projects/{projectId}/webhooks/{webhookId}/deliveries/{deliveryId}/redeliver` | | The new `WebhookDeliveryInfo` |

```sh
curl -s -X POST $TS_URL/webhooks \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -d '{
    "url": "https://example.com/hooks/terrascale",
    "events": ["document.created", "document.updated", "backup.completed"],
    "description": "search indexer"
  }'
```

```json
{
  "id": "01JFHOOK...",
  "projectId": "01JFPROJ...",
  "url": "https://example.com/hooks/terrascale",
  "secret": "whsec_...",
  "secretPrefix": "whsec_3f9a1c...",
  "events": ["document.created", "document.updated", "backup.completed"],
  "enabled": true,
  "description": "search indexer",
  "createdAt": "2026-12-03T10:10:00+00:00",
  "updatedAt": "2026-12-03T10:10:00+00:00"
}
```

The `secret` is shown once. A project holds up to `TS_WEBHOOKS_MAX_PER_PROJECT` (default 50) webhooks; creating one more returns `409 webhook_limit_exceeded`. `description` is at most 512 characters, and the URL is checked against the [target rules](#delivery-and-retries) on create and update.

The deliveries list is newest first. `limit` is 1 to 100 (default 50); pass the returned `nextCursor` as `before` to get the next page. `nextCursor` is omitted on the last page.

### Test

`POST .../test` delivers a `webhook.ping` synchronously and answers once your endpoint responds or times out. The response is the recorded delivery, so `status` is already `delivered` or `failed`, with `lastStatusCode`, `lastError` and `lastDurationMs`. A ping is a single attempt with no retries, works on disabled webhooks, and never trips the circuit breaker.

Pings are limited to one every 2 seconds per webhook and four in flight per node; excess requests get `429 webhook_ping_rate_limited` with `Retry-After`.

### Rotate the secret

`POST .../rotate-secret` returns a new `whsec_...` secret once. For the next 24 hours (`previousSecretExpiresAt`), every delivery is signed with both secrets, so you can roll the new secret out to your receivers without dropping events:

```
X-TerraScale-Signature: t=1733220000,v1={hex HMAC with new secret},v1={hex HMAC with old secret}
```

Accept a delivery when any `v1` value matches a secret you hold. After the grace period only the new secret signs.

### Redeliver

`POST .../deliveries/{deliveryId}/redeliver` queues a fresh delivery with the original event id, type and payload, and a full retry budget. The original must have finished (`delivered` or `failed`); a delivery that is still `pending` or `retrying` returns `409 delivery_in_progress`. The new delivery is signed with the webhook's current secret (plus the previous one during a rotation grace period).

## Events

| Event | Fired when | `data` |
| --- | --- | --- |
| `document.created` | A document is inserted, or an upsert creates it | `database`, `collection`, `documentId`, `document` (the document's `data`), `truncated` |
| `document.updated` | A document is updated, or an upsert replaces it | Same as above |
| `document.deleted` | A document is deleted | `database`, `collection`, `documentId`, `truncated` |
| `collection.created` | A collection is created | `database`, `collection` |
| `collection.deleted` | A collection is dropped | `database`, `collection` |
| `database.created` | A database is created | `database` |
| `database.deleted` | A database is deleted | `database` |
| `file.uploaded` | An object is written | `bucket`, `key`, `sizeBytes` |
| `file.deleted` | An object is deleted | `bucket`, `key` |
| `backup.completed` | A backup finishes | `databaseId`, `objectKey`, `rawBytes`, `compressedBytes`, `rawSha256` |
| `backup.failed` | A backup fails | `database`, `backupId`, `reason` |
| `backup.restored` | A backup is restored | `database`, `backupId`, `restoreEpoch` |
| `backup.deleted` | A backup is deleted | `database`, `backupId` |
| `project.deleted` | The project is deleted | `{}` |
| `billing.updated` | The account plan or status changes | `userId`, `planSlug`, `status` |

Documents larger than 64 KiB are sent without `document` and with `truncated: true`; fetch them by id instead. The test endpoint sends `webhook.ping` with `webhookId` and `message`; it cannot be subscribed to.

## Payload

Every delivery is a `POST` with a JSON envelope:

```json
{
  "id": "evt_01JF...",
  "type": "document.created",
  "projectId": "01JFPROJ...",
  "createdAt": "2026-12-03T10:00:10+00:00",
  "data": {
    "database": "main",
    "collection": "posts",
    "documentId": "01JFPOST...",
    "document": { "title": "Hello TerraScale", "views": 0 },
    "truncated": false
  }
}
```

| Header | Value |
| --- | --- |
| `X-TerraScale-Signature` | `t={unixSeconds},v1={hex HMAC-SHA256}`, with a second `v1=` during a [secret rotation](#rotate-the-secret) |
| `X-TerraScale-Event` | The event type |
| `X-TerraScale-Delivery` | Unique delivery id, stable across retries |
| `User-Agent` | `TerraScale-Webhooks/1.0` |

## Verify signatures

The signature is the lowercase hex HMAC-SHA256 of `{t}.{raw body}` keyed with your full `whsec_...` secret (the UTF-8 string, not decoded). Verify it against the raw bytes before parsing, accept any matching `v1`, and reject old timestamps to stop replays.

Both SDKs ship a verifier that handles dual signatures and a timestamp tolerance (5 minutes by default):

::: code-group

```ts [TypeScript]
import { verifyWebhookSignature, WEBHOOK_SIGNATURE_HEADER } from '@terrascale/sdk'

const raw = new Uint8Array(await request.arrayBuffer())
const verified = await verifyWebhookSignature(
  process.env.TS_WEBHOOK_SECRET ?? '',
  request.headers.get(WEBHOOK_SIGNATURE_HEADER),
  raw
)
if (!verified.ok) {
  return new Response(null, { status: 400 })
}
```

```csharp [.NET]
using TerraScale.Sdk;

var verified = WebhookSignature.Verify(
    secret,
    request.Headers[WebhookSignature.HeaderName],
    rawBody,
    tolerance: TimeSpan.FromMinutes(5));
if (verified is WebhookSignatureRejected rejected)
{
    return Results.BadRequest(rejected.Reason);
}
```

:::

The TypeScript verifier resolves to an `SdkResult` whose `data` holds the signed `timestamp` and the index of the matching `v1` value ([details](/sdk-typescript#verify-signatures)). The .NET verifier returns a `WebhookSignatureOutcome` union of `WebhookSignatureVerified` and `WebhookSignatureRejected` ([details](/sdk-dotnet#verify-signatures)).

Without an SDK, in Node.js:

```ts
import { createHmac, timingSafeEqual } from 'node:crypto'

export function verify(secret: string, header: string, rawBody: Buffer, toleranceSeconds = 300): boolean {
  const parts = header.split(',').map((part) => part.split('=', 2) as [string, string])
  const t = parts.find(([key]) => key === 't')?.[1]
  const timestamp = Number(t)
  if (!t || !Number.isFinite(timestamp) || Math.abs(Date.now() / 1000 - timestamp) > toleranceSeconds) {
    return false
  }
  const expected = createHmac('sha256', secret).update(`${t}.`).update(rawBody).digest()
  return parts
    .filter(([key]) => key === 'v1')
    .some(([, hex]) => {
      const received = Buffer.from(hex, 'hex')
      return received.length === expected.length && timingSafeEqual(received, expected)
    })
}
```

## Delivery and retries

- Any `2xx` response marks the delivery `delivered`. Redirects are not followed.
- **Fail fast**: `400`, `401`, `403`, `404`, `410` and `422` mark the delivery `failed` at once, without retries, because retrying will not fix them. A target blocked by the address rules fails the same way.
- **Retries**: other `4xx` and `3xx` responses, `429`, `5xx`, network errors and timeouts after `TS_WEBHOOKS_TIMEOUT_SECONDS` (default 10) schedule a retry, up to `TS_WEBHOOKS_MAX_ATTEMPTS` (default 8) attempts in total, then the delivery is `failed`.
- **Schedule**: retries wait about 1 minute, 5 minutes, 15 minutes, 1 hour, 3 hours, 6 hours, then 12 hours for every later attempt, with ±20% jitter. `TS_WEBHOOKS_BASE_RETRY_SECONDS` scales the whole schedule (default 5 keeps it as listed; 10 doubles it), capped at one day. A `Retry-After` header on the response replaces the computed delay, capped at one hour.
- Delivery status is `pending`, `retrying`, `delivered` or `failed`, with `attemptCount`, `maxAttempts`, `lastStatusCode`, `lastError`, `lastDurationMs` and `nextAttemptAt` in the deliveries list. History is kept for `TS_WEBHOOKS_DELIVERY_RETENTION_DAYS` (default 14).
- Targets must be public `https://` URLs. Private, link-local and loopback addresses are blocked, including after DNS resolution.

### Circuit breaker

Each webhook has a per-node circuit breaker. Five consecutive unhealthy attempts (`5xx`, `429`, network error or timeout) open it for 30 seconds, doubling on every further failure up to 10 minutes. While it is open, due deliveries for that webhook wait instead of being attempted, so a down receiver does not burn through its retry budget. Any response below `500` other than `429`, including a fail-fast `4xx`, closes the breaker again. Open breakers are counted in [`/internal/metrics`](/architecture#health).

## Errors

| Status | `code` | Cause |
| --- | --- | --- |
| `400` | `validation_error` | Bad URL, blocked target, unknown event or description too long |
| `400` | `invalid_limit` | `limit` is not a positive integer |
| `403` | `insufficient_scope` | API key without the `admin` scope |
| `403` | `api_key_required` | A user session called a short `/webhooks/...` route; use `/projects/{projectId}/webhooks/...` |
| `404` | `webhook_not_found` | Unknown webhook or delivery id |
| `409` | `webhook_limit_exceeded` | The project already has `TS_WEBHOOKS_MAX_PER_PROJECT` webhooks |
| `409` | `delivery_in_progress` | Redelivering a delivery that has not finished |
| `429` | `webhook_ping_rate_limited` | Test pings too frequent |
| `503` | `feature_unavailable` | Webhooks are not enabled on this node |

## SDKs

- TypeScript: [`ts.webhooks(projectId)`](/sdk-typescript#webhooks) and `verifyWebhookSignature()`
- .NET: [`client.Webhooks(projectId)`](/sdk-dotnet#webhooks) and `WebhookSignature.Verify()`

Both SDK webhook clients take the project id and call the `/projects/{projectId}/webhooks/...` routes, which accept an `admin` API key for that project as well as the owner's session.
