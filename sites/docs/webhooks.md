# Webhooks

Webhooks push signed JSON events to your HTTPS endpoint when documents, files, backups or billing change.

## Routes

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects/{projectId}/webhooks` | `CreateWebhookRequest` | `201` with the one-time `secret` |
| `GET` | `/projects/{projectId}/webhooks` | | `{ "webhooks": WebhookInfo[] }` |
| `GET` | `/projects/{projectId}/webhooks/{webhookId}` | | `WebhookInfo` |
| `PATCH` | `/projects/{projectId}/webhooks/{webhookId}` | Any of `url`, `events`, `enabled`, `description` | `WebhookInfo` |
| `DELETE` | `/projects/{projectId}/webhooks/{webhookId}` | | `{ "id": "...", "deleted": true }` |
| `POST` | `/projects/{projectId}/webhooks/{webhookId}/test` | | Queues a `webhook.ping` delivery |
| `GET` | `/projects/{projectId}/webhooks/{webhookId}/deliveries?limit=50` | | `{ "deliveries": WebhookDeliveryInfo[] }` |

```sh
curl -s -X POST $TS_URL/projects/$TS_PROJECT/webhooks \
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

The `secret` is shown once. A project holds up to `TS_WEBHOOKS_MAX_PER_PROJECT` (default 50) webhooks; more return `webhook_limit_exceeded`.

## Events

| Event | Fired when | `data` |
| --- | --- | --- |
| `document.created` | A document is inserted, or an upsert creates it | `database`, `collection`, `documentId`, `document` (the document's `data`), `truncated` |
| `document.updated` | A document is updated, or an upsert replaces it | Same as above |
| `document.deleted` | A document is deleted | `database`, `collection`, `documentId`, `truncated` |
| `file.uploaded` | An object is written | `bucket`, `key`, `sizeBytes` |
| `file.deleted` | An object is deleted | `bucket`, `key` |
| `backup.completed` | A backup finishes | `databaseId`, `objectKey`, `rawBytes`, `compressedBytes`, `rawSha256` |
| `billing.updated` | The account plan or status changes | `userId`, `planSlug`, `status` |

Documents larger than 64 KiB are sent without `document` and with `truncated: true`; fetch them by id instead. The test endpoint sends `webhook.ping`.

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
| `X-TerraScale-Signature` | `t={unixSeconds},v1={hex HMAC-SHA256}` |
| `X-TerraScale-Event` | The event type |
| `X-TerraScale-Delivery` | Unique delivery id, stable across retries |
| `User-Agent` | `TerraScale-Webhooks/1.0` |

## Verify signatures

The signature is the lowercase hex HMAC-SHA256 of `{t}.{raw body}` keyed with your `whsec_...` secret. Verify it against the raw bytes before parsing, and reject old timestamps to stop replays.

```ts
import { createHmac, timingSafeEqual } from 'node:crypto'

export function verify(secret: string, header: string, rawBody: string, toleranceSeconds = 300): boolean {
  const parts = Object.fromEntries(header.split(',').map((part) => part.split('=', 2) as [string, string]))
  const timestamp = Number(parts.t)
  if (!Number.isFinite(timestamp) || Math.abs(Date.now() / 1000 - timestamp) > toleranceSeconds) {
    return false
  }
  const expected = createHmac('sha256', secret).update(`${parts.t}.${rawBody}`).digest()
  const received = Buffer.from(parts.v1 ?? '', 'hex')
  return received.length === expected.length && timingSafeEqual(received, expected)
}
```

## Delivery and retries

- Any `2xx` response marks the delivery `delivered`. Anything else, or a timeout after `TS_WEBHOOKS_TIMEOUT_SECONDS` (default 10), schedules a retry.
- Retries back off exponentially from `TS_WEBHOOKS_BASE_RETRY_SECONDS` (default 5, multiplied by 5 per attempt, capped at one day) up to `TS_WEBHOOKS_MAX_ATTEMPTS` (default 5), then the delivery is `failed`.
- Delivery status is `pending`, `retrying`, `delivered` or `failed`, with `attemptCount`, `lastStatusCode`, `lastError` and `lastDurationMs` in the deliveries list. History is kept for `TS_WEBHOOKS_DELIVERY_RETENTION_DAYS` (default 14).
- Targets must be public `https://` URLs. Private, link-local and loopback addresses are blocked, including after DNS resolution.

## SDKs

- TypeScript: [`ts.webhooks(projectId)`](/sdk-typescript#webhooks)
- .NET: [`client.Webhooks(projectId)`](/sdk-dotnet#webhooks)
