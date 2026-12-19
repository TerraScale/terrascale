using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.Views;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

public static class DocsCatalog
{
    public static DocsPageEntry Overview { get; } = new(
        string.Empty,
        "Introduction",
        "Getting started",
        "Document database with real foreign keys, live queries, webhooks, auth, files and billing on terrascale.tech.",
        typeof(DocsOverviewPage));

    public static IReadOnlyList<DocsPageEntry> All { get; } =
    [
        Overview,
        new(
            "quickstart",
            "Quickstart",
            "Getting started",
            "Create a project and an API key, install an SDK for .NET, TypeScript, Go or Rust, then create, insert and query your first documents.",
            typeof(QuickstartPage)),
        new(
            "data-model",
            "Data model",
            "Database engine",
            "Choose ordinary or per-tenant databases, publish versioned schemas, try changes in a schema branch from the CLI and connect collections with relationships.",
            typeof(DataModelPage)),
        new(
            "querying",
            "Querying",
            "Database engine",
            "Every read, aggregation and search compiles to parameterized SQL with shorthand filters, cursor pagination, includes, full-text search and filtered vector search.",
            typeof(QueryingPage)),
        new(
            "free-reads",
            "Free repeat reads",
            "Database engine",
            "See how the Free Read CDN counts cache fills, verify a hit and estimate database operations on every hosted plan.",
            typeof(FreeReadsPage)),
        new(
            "realtime",
            "Realtime",
            "Database engine",
            "Watch query results from every SDK, stream live query diffs or full snapshots, and follow resumable change feeds over Server-Sent Events.",
            typeof(RealtimePage)),
        new(
            "sdk-dotnet",
            ".NET SDK",
            "SDKs",
            "Use the .NET 11 SDK to resolve personal databases, track schema rollouts and handle typed collections, vector search and live queries with exhaustive union outcomes.",
            typeof(SdkDotnetPage)),
        new(
            "sdk-typescript",
            "TypeScript SDK",
            "SDKs",
            "Use @terrascale/sdk with generated schema types, shared queues, vector search and usePaginatedQuery, and resolve personal databases and run schema rollouts from a trusted backend.",
            typeof(SdkTypeScriptPage)),
        new(
            "sdk-go",
            "Go SDK",
            "SDKs",
            "Use the standard-library Go client for shared queues, personal databases, background schema rollouts, typed documents, vector search, streaming iterators and live queries.",
            typeof(SdkGoPage)),
        new(
            "sdk-rust",
            "Rust SDK",
            "SDKs",
            "Manage personal databases, schema rollouts, documents and vector search with the async Rust SDK for Tokio, reqwest with rustls and SdkResult<T> error handling.",
            typeof(SdkRustPage)),
        new(
            "auth-and-billing",
            "Auth & billing",
            "Platform",
            "Manage accounts, MFA, scoped API keys, OAuth/OIDC clients, team roles, audit logs and Stripe plans from one origin.",
            typeof(AuthAndBillingPage)),
        new(
            "apps",
            "Apps",
            "Platform",
            "Build a C# app with a live page, a JSON API and private files. Run it locally, deploy it, check recent executions, roll back and run TypeScript scheduled jobs.",
            typeof(AppsPage)),
        new(
            "files",
            "Files",
            "Platform",
            "Upload and download files in project buckets, verify SHA-256 checksums, stream byte ranges and use conditional ETag requests.",
            typeof(FilesPage)),
        new(
            "webhooks",
            "Webhooks",
            "Platform",
            "Receive HMAC-SHA256 signed JSON events over HTTPS with automatic retries, delivery logs and zero-downtime secret rotation.",
            typeof(WebhooksPage)),
        new(
            "operations",
            "Operations",
            "Platform",
            "Manage storage tiers, backups and restores, check project usage and inspect recent app executions.",
            typeof(OperationsPage)),
        new(
            "architecture",
            "Architecture",
            "Architecture",
            "Choose regions for your databases, enforce read-your-writes with causal bookmarks and accelerate reads through the edge Read CDN.",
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
