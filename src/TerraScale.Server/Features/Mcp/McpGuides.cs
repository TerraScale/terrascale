using System.Collections.Frozen;

namespace TerraScale.Server.Features.Mcp;

internal static class McpGuides
{
    private sealed record Guide(string Topic, string Summary, string Workflow);

    private static readonly Guide[] Topics =
    [
        new("quickstart", "From sign-in to your first document.", "Call me, then login if needed. Use inspect to choose a project and use_context to validate it. Resend its headers. Search for createProjectDatabase and createProjectCollection, choose Schemaless for flexible JSON, then createProjectDocument with body {id:'note1',title:'Hello'}. Read it with getProjectDocument and the returned bookmark."),
        new("auth", "Choose a user session, PKCE or a scoped project key.", "Use login with method browser for PKCE discovery. For email_code send email once, then repeat with the six-digit code. Complete MFA with challenge_token and code. Send Authorization on each call. Use project-scoped operations for sessions and short routes for server-side keys. Revoke sessions with sign_out."),
        new("queries", "Filter, project and page documents.", "Use queryDocuments with where {status:'open',score:{gte:10}}, sort ['-score'], select ['title','score'] and limit 20. For nested fields use {op:'Eq',field:'meta.tag',value:'core'}. Reuse nextCursor with the same filter and ordering. For listDocuments use comma-separated sort and select. To compare two fields send where {op:'Gt',args:[{field:'qty'},{field:'cap'}]}. In queryDocuments, select {as:'total',expr:{op:'Mul',args:[{field:'qty'},{field:'price'}]}} adds a computed value and sort [{expr:...,direction:'Desc'}] orders by one. Whole-number arithmetic that leaves 64 bits fails with 422 expression_overflow."),
        new("vector-search", "Rank documents by embedding similarity.", "Store numeric arrays from the same embedding model in one field. Run vector search with field, a nonzero query vector of matching dimension, a small limit and an optional where filter. Filter by tenant before ranking and evaluate results on representative queries."),
        new("relations", "Link typed collections and load related documents.", "Create the parent collection first. Add a relation from the child reference field, choose a deletion policy and insert the parent before the child. Read with include [{relation:'author'}] on a query. Inspect the definition for exact relation names."),
        new("transactions", "Commit dependent writes atomically within a database.", "Send operations in dependency order, for example {operations:[{op:'Create',collection:'notes',id:'note1',data:{title:'Hello'}}]}. A constraint failure rolls back the transaction. Verify stable IDs before retrying after a timeout. Forward the commit bookmark to readers."),
        new("caching", "Balance fresh reads with cache reuse.", "Use SDK GET reads to reuse scoped read tokens and ETags. Keep caches isolated by identity and query. Revalidate unchanged responses with If-None-Match. Forward the latest bookmark for read-your-writes across regions. Use bypass_cache for an explicit fresh read."),
        new("tenancy", "Provision isolated databases per tenant.", "From a trusted backend use tenancy:manage to ensure a tenant with a stable external identity, then provision its database. Resolve it through the database directory. Verify the caller's membership before choosing the database and keep administrative keys private."),
        new("files", "Store objects and reference them from documents.", "Create a bucket with createBucket, choose a stable object key and upload with putObject before writing its reference. Send text bodies as strings. For binary data base64-encode the body and pass body_encoding base64 to execute. Downloads that are not text come back base64 with encoding base64. Use files:write for uploads and files:read for downloads. Reconcile unreferenced objects after failed writes."),
        new("webhooks", "Process change notifications reliably.", "Register an HTTPS endpoint for the events you need. Verify signatures against the raw request body, deduplicate deliveries, persist work before acknowledging and inspect failed deliveries before replaying. Keep signing secrets separate from API keys."),
        new("backups", "Plan snapshots and restoration.", "Use backups:manage to create and list snapshots. Record the database and snapshot ID, verify completion and rehearse recovery on isolated data. Before restoring, pause writes and take a fresh recovery snapshot. Validate collections and counts before reopening traffic."),
        new("queues", "Run a durable job queue with the TypeScript SDK.", "Use createJobQueue(db), run setup once, then schedule jobs with stable IDs. Start workers with distinct worker IDs and bounded concurrency. Workers claim due jobs with leases. Keep handlers idempotent, set retry limits and review failed jobs before retrying."),
        new("apps", "Deploy and operate a hosted app.", "Package a supported app, select the owning project and review deploy requirements with describe_tool. Separate deploy and invoke permissions. Test the deployed version, inspect logs without exposing secrets and retain the previous version for rollback."),
        new("billing", "Check usage, compare plans and start checkout.", "Use a signed-in user session. Read getSubscription and getAccountUsage first, then listPlans and listProviders. Start an upgrade with createCheckout {planSlug, provider, successUrl, cancelUrl} using URLs on this TerraScale origin and give the returned url to the user to pay. The account email must be verified. Manage payment methods with createPortal {returnUrl}. Cap spending with setRequestBudget. Check getSubscription again before retrying a checkout."),
    ];

    private static readonly McpPayload Index = McpPayload.Tool(new { topics = Topics.Select(g => new { g.Topic, g.Summary }) });
    private static readonly FrozenDictionary<string, McpPayload> Pages = Topics.ToFrozenDictionary(g => g.Topic, g => McpPayload.Tool(g), StringComparer.Ordinal);

    public static McpResult Read(string? topic) => topic is null or "list"
        ? Index
        : Pages.TryGetValue(topic, out var guide)
            ? guide
            : new McpFailure(new { message = "Unknown topic. Use guide with topic list." });
}
