using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.Views;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

public static class DocsCatalog
{
    public const string GetStarted = "Get started";
    public const string Database = "Database";
    public const string Sdks = "SDKs";
    public const string Platform = "Platform";
    public const string Operate = "Operate";

    public static DocsPageEntry Overview { get; } = new(
        string.Empty,
        "Introduction",
        GetStarted,
        "TerraScale is a hosted document database. Create a database with one request, then query it from .NET, TypeScript, Go, Rust or plain HTTP.",
        typeof(DocsOverviewPage));

    public static IReadOnlyList<DocsPageEntry> All { get; } =
    [
        Overview,
        new(
            "quickstart",
            "Quickstart",
            GetStarted,
            "Create an API key, install an SDK and run one program that creates a database and a collection, inserts a document and queries it back.",
            typeof(QuickstartPage)),
        new(
            "http-api",
            "HTTP walkthrough",
            GetStarted,
            "Use TerraScale with curl: register, create a project and key, create a database, insert and query documents, and keep a query live.",
            typeof(HttpApiPage)),
        new(
            "data-model",
            "Data model",
            Database,
            "Projects, databases, collections and documents. Schema, Schemaless and Hybrid modes, field types, relationships, indexes and schema changes.",
            typeof(DataModelPage)),
        new(
            "querying",
            "Querying",
            Database,
            "Filters, sorting, projection, pagination, relations, aggregations, full-text search, bulk writes, export and transactions.",
            typeof(QueryingPage)),
        new(
            "realtime",
            "Realtime",
            Database,
            "Live queries that stream result diffs over Server-Sent Events, raw change streams with cursors, and Datastar patterns.",
            typeof(RealtimePage)),
        new(
            "sdk-dotnet",
            ".NET SDK",
            Sdks,
            "TerraScale.Sdk: a typed, Native AOT compatible .NET 11 client with exhaustive union outcomes for documents, live queries, queues, email, container stacks and Wasm apps.",
            typeof(SdkDotnetPage),
            ".NET"),
        new(
            "sdk-typescript",
            "TypeScript SDK",
            Sdks,
            "@terrascale/sdk: a typed TypeScript client with zero dependencies for Node.js, Bun, Deno, Workers and browsers, plus React hooks, queues, email, stacks and Wasm apps.",
            typeof(SdkTypeScriptPage),
            "TypeScript"),
        new(
            "sdk-go",
            "Go SDK",
            Sdks,
            "The TerraScale Go client: standard library only, generics and iterators, errors as values, and live queries.",
            typeof(SdkGoPage),
            "Go"),
        new(
            "sdk-rust",
            "Rust SDK",
            Sdks,
            "terrascale-sdk: a typed, async, panic-free Rust client on Tokio returning SdkResult for documents, live updates, queues, email, container stacks and Wasm apps.",
            typeof(SdkRustPage),
            "Rust"),
        new(
            "auth-and-billing",
            "Auth and billing",
            Platform,
            "Sessions, scoped API keys, team members, audit log, OAuth and OIDC, feature gates and the Free, Pro and Scale plans.",
            typeof(AuthAndBillingPage)),
        new(
            "files",
            "Files",
            Platform,
            "Upload and download files in project buckets, verify checksums and manage object versions.",
            typeof(FilesPage)),
        new(
            "webhooks",
            "Webhooks",
            Platform,
            "Signed JSON events for documents, collections, databases, files, backups and billing, with retries and signature checks.",
            typeof(WebhooksPage)),
        new(
            "apps",
            "Apps",
            Platform,
            "Deploy C# and Rust WebAssembly components. Build live pages and JSON APIs, choose a primary region and roll back a release.",
            typeof(AppsPage)),
        new(
            "stacks",
            "Container Stacks",
            Platform,
            "Deploy containers together in one or more regions. Use a TOML or Docker Compose file for a web service, private sidecars and persistent volumes.",
            typeof(StacksPage)),
        new(
            "queues",
            "Queues and email",
            Platform,
            "Schedule project jobs, lease work from a queue and send transactional email. Handle retries and interruptions across regions.",
            typeof(QueuesPage)),
        new(
            "operations",
            "Operations",
            Operate,
            "Where hosted data is stored, storage tiering, snapshot backups and restore, and per-project analytics.",
            typeof(OperationsPage)),
        new(
            "architecture",
            "Architecture",
            Operate,
            "Choose regions for your databases, read recent changes across regions and connect your application to the service.",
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
