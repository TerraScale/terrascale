using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static class WebhooksSnippets
{
    public const string S01 = """
        curl -s -X POST $TS_URL/webhooks \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "url": "https://example.com/hooks/terrascale",
            "events": ["document.created", "document.updated", "backup.completed"],
            "description": "search indexer"
          }'
        """;

    public const string S02 = """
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
          "updatedAt": "2026-12-03T10:10:00+00:00",
          "database": null
        }
        """;

    public const string S03 = """
        X-TerraScale-Signature: t=1733220000,v1={hex HMAC with new secret},v1={hex HMAC with old secret}
        """;

    public const string S04 = """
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
        """;

    public const string S06 = """
        curl -s -X POST $TS_URL/webhooks \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{
            "url": "https://example.com/hooks/orders-index",
            "database": "orders",
            "events": ["document.created", "document.updated", "document.deleted", "backup.failed"],
            "description": "orders search index"
          }'
        """;

    public const string S05 = """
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
        """;

    public static readonly DocsCodeTab[] Group01 =
    [
        new("TypeScript", "TypeScript", """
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
            """),
        new(".NET", "C#", """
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
            """),
    ];
}
