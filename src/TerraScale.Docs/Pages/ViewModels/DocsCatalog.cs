using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.Views;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

public static class DocsCatalog
{
    public static DocsPageEntry Overview { get; } = new(
        string.Empty,
        "Introduction",
        "TerraScale Docs — Multi-Region Document Database & Auth",
        "Getting started",
        "Build with TerraScale: multi-region document database with real foreign keys, live queries, vector search, built-in auth, files, webhooks and SDKs.",
        typeof(DocsOverviewPage));

    public static IReadOnlyList<DocsPageEntry> All { get; } =
    [
        Overview,
        new(
            "quickstart",
            "Quickstart",
            "TerraScale Quickstart — Run Your First Query in 5 Mins",
            "Getting started",
            "Create a free project, mint an API key, install the .NET, TypeScript, Go or Rust SDK, and insert, query and stream live documents in minutes.",
            typeof(QuickstartPage)),
        new(
            "data-model",
            "Data model",
            "Data Model, Schemas & Tenant Databases — TerraScale Docs",
            "Database engine",
            "Design schemaless, hybrid or strict collections with real foreign keys, versioned schemas, schema branches and isolated per-tenant databases.",
            typeof(DataModelPage)),
        new(
            "consistency",
            "Concurrent writes",
            "Concurrent Writes & Last Write Wins — TerraScale Docs",
            "Database engine",
            "How TerraScale settles two writes to the same document: the last write wins by default, strong consistency for a database when you need it, what conditional writes, unique fields and transactions guarantee, and patterns that work.",
            typeof(ConsistencyPage)),
        new(
            "querying",
            "Querying",
            "Querying, Full-Text & Vector Search — TerraScale Docs",
            "Database engine",
            "Filter, sort and paginate JSON documents with parameterized queries, nested includes, aggregations, BM25 full-text search and filtered vector search.",
            typeof(QueryingPage)),
        new(
            "free-reads",
            "Free repeat reads",
            "Free Repeat Reads & Edge Read CDN — TerraScale Docs",
            "Database engine",
            "Serve identical GET reads at $0 from the hosted Free Read CDN with 60s fresh caching, 300s stale-while-revalidate, hit verification and billing math.",
            typeof(FreeReadsPage)),
        new(
            "realtime",
            "Realtime",
            "Realtime Channels, Live Queries & SSE Streams — TerraScale Docs",
            "Database engine",
            "Broadcast ephemeral events and track presence over WebSocket channels, watch query results with TerraScale Live, and stream resumable changes over SSE.",
            typeof(RealtimePage)),
        new(
            "queues",
            "Queues",
            "Durable Message Queues & Workers — TerraScale Docs",
            "Database engine",
            "Send delayed, deduplicated and ordered messages inside each database, consume with leases and batch acknowledgements, and replay dead letters.",
            typeof(QueuesPage)),
        new(
            "sdk-dotnet",
            ".NET SDK",
            ".NET 11 SDK (Native AOT C#) Reference — TerraScale Docs",
            "SDKs",
            "Build Native AOT-safe .NET 11 apps with TerraScale: exhaustive union outcomes, typed collections, vector search, live queries and tenant rollouts.",
            typeof(SdkDotnetPage)),
        new(
            "sdk-typescript",
            "TypeScript SDK",
            "TypeScript, React & Next.js SDK Guide — TerraScale Docs",
            "SDKs",
            "Use terrascale with generated schema types, zero dependencies, React and Next.js hooks, live queries, vector search, queues and tenant rollouts.",
            typeof(SdkTypeScriptPage)),
        new(
            "sdk-go",
            "Go SDK",
            "Go 1.24+ SDK Reference (Stdlib-Only) — TerraScale Docs",
            "SDKs",
            "Connect Go 1.24+ services with our zero-dependency stdlib client: context-first calls, generics, iter.Seq2 streams, vector search and live queries.",
            typeof(SdkGoPage)),
        new(
            "sdk-rust",
            "Rust SDK",
            "Rust SDK Reference (Tokio & Serde) — TerraScale Docs",
            "SDKs",
            "Write panic-free async Rust 1.88+ services with terrascale-sdk on Tokio and rustls: SdkResult error handling, typed collections, search and live streams.",
            typeof(SdkRustPage)),
        new(
            "auth-and-billing",
            "Auth & billing",
            "Auth, OIDC, API Keys, Teams & Billing — TerraScale Docs",
            "Platform",
            "Configure email and social login, MFA, scoped API keys, OAuth/OIDC clients, team roles, audit logs, hosted sign-in pages and multi-provider billing.",
            typeof(AuthAndBillingPage)),
        new(
            "user-pools",
            "User pools",
            "User Pools: Sign-In for Your Own Users — TerraScale Docs",
            "Platform",
            "Sign your own users up and in from your server with passwords, MFA, passkeys and Google or GitHub, import ASP.NET Identity hashes and revoke sessions at once.",
            typeof(UserPoolsPage)),
        new(
            "apps",
            "Apps",
            "Hosted Apps — TerraScale Docs",
            "Platform",
            "Build and deploy WebAssembly apps with built-in auth, databases, files, queues, jobs, secrets, signing and realtime.",
            typeof(AppsPage),
            Stage: ReleaseStage.Alpha),
        new(
            "apps-services",
            "App services",
            "App Services: Data, Files, Queues, Secrets & Signing — TerraScale Docs",
            "Platform",
            "Call databases, files, queues, cron and delayed jobs, encrypted secrets, outbound HTTPS with mTLS and XML signing (including NF-e) from hosted apps.",
            typeof(AppsServicesPage)),
        new(
            "apps-realtime",
            "App realtime",
            "App Realtime: Live Pages, AI Streaming & Sockets — TerraScale Docs",
            "Platform",
            "Stream live HTML updates, proxy AI server-sent events and run WebSockets with best-effort multi-server rooms from hosted apps.",
            typeof(AppsRealtimePage)),
        new(
            "apps-deploy",
            "Deploy & operate apps",
            "Deploy, Route & Operate Hosted Apps — TerraScale Docs",
            "Platform",
            "Deploy releases, previews, tenant pins and rollouts, configure routes, custom domains, logs, CI, app sign-in and one-time payments.",
            typeof(AppsDeployPage)),
        new(
            "apps-verticals",
            "Multi-app verticals",
            "Multi-App Verticals & Tenancy — TerraScale Docs",
            "Platform",
            "Compose multi-tenant products from several hosted apps on one domain with mounts, feature flags, scoped bindings, rollouts and shared assets.",
            typeof(AppsVerticalsPage)),
        new(
            "apps-abi",
            "App ABI v2 reference",
            "App ABI v2 Reference — TerraScale Docs",
            "Platform",
            "Binary frame layout, host imports, exports, directives, manifest validation and limits for building TerraScale WebAssembly guest SDKs.",
            typeof(AppsAbiPage)),
        new(
            "apps-observability",
            "App observability",
            "App Observability: Errors, Analytics, Traces and Alerts — TerraScale Docs",
            "Platform",
            "Automatic error tracking, analytics without cookies, request traces, custom metrics, readable stacks, alerts, retention and privacy facts for hosted apps.",
            typeof(AppsObservabilityPage)),
        new(
            "functions",
            "Functions",
            "JavaScript Functions (Alpha) Guide — TerraScale Docs",
            "Platform",
            "Write isolated JavaScript functions triggered by calls, native queues, cron schedules or strict HTTP routes with secrets, files, fetch and all nine SDKs.",
            typeof(FunctionsPage)),
        new(
            "files",
            "Files",
            "File Storage, Buckets & SHA-256 Guide — TerraScale Docs",
            "Platform",
            "Store, stream and verify binary objects in project buckets with SHA-256 digests, ETag caching, byte ranges and direct transfers via files.terrascale.tech.",
            typeof(FilesPage)),
        new(
            "webhooks",
            "Webhooks",
            "Signed Webhooks, Retries & Rotation — TerraScale Docs",
            "Platform",
            "Receive HMAC-SHA256 signed JSON webhooks for documents, files and backups with automatic retries, delivery logs and 24-hour dual-secret rotation.",
            typeof(WebhooksPage)),
        new(
            "operations",
            "Operations",
            "Backups, Storage Tiers & Usage Metrics — TerraScale Docs",
            "Platform",
            "Manage hot and cold database storage tiers, create and restore point-in-time snapshot backups, monitor project usage and inspect recent app executions.",
            typeof(OperationsPage)),
        new(
            "architecture",
            "Architecture",
            "Multi-Region Architecture & Edge CDN — TerraScale Docs",
            "Architecture",
            "Choose database regions across GRU, FRA and SJC, enforce read-your-writes with causal bookmarks, isolate database files and accelerate reads at the edge.",
            typeof(ArchitecturePage)),
    ];

    public static IReadOnlyList<DocsSectionGroup> Groups { get; } = BuildGroups();

    public static DocsLookupOutcome Find(string? slug)
    {
        var normalized = (slug ?? string.Empty).Trim().Trim('/');
        foreach (var page in All)
        {
            if (string.Equals(page.Slug, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return new DocsPageFound(page);
            }
        }

        return new DocsPageMissing(normalized);
    }

    public static (DocsPageEntry? Previous, DocsPageEntry? Next) Adjacent(string slug)
    {
        for (var i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Slug, slug, StringComparison.Ordinal))
            {
                return (i > 0 ? All[i - 1] : null, i + 1 < All.Count ? All[i + 1] : null);
            }
        }

        return (null, null);
    }

    private static List<DocsSectionGroup> BuildGroups()
    {
        var groups = new List<DocsSectionGroup>();
        foreach (var page in All)
        {
            if (groups.Count > 0 && string.Equals(groups[^1].Name, page.Section, StringComparison.Ordinal))
            {
                ((List<DocsPageEntry>)groups[^1].Pages).Add(page);
            }
            else
            {
                groups.Add(new DocsSectionGroup(page.Section, new List<DocsPageEntry> { page }));
            }
        }

        return groups;
    }
}
