using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.Views;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

public static class DocsCatalog
{
    public static DocsPageEntry Overview { get; } = new(
        string.Empty,
        "Introduction",
        "Getting Started",
        "Document database on SQLite with real foreign keys, live queries, webhooks, auth, files and billing on terrascale.tech.",
        typeof(DocsOverviewPage));

    public static IReadOnlyList<DocsPageEntry> All { get; } =
    [
        Overview,
        new(
            "quickstart",
            "Quickstart",
            "Getting Started",
            "Create a project and an API key, install an SDK for .NET, TypeScript, Go or Rust, then create, insert and query your first documents.",
            typeof(QuickstartPage)),
        new(
            "data-model",
            "Data Model",
            "Database Engine",
            "Each project owns any number of databases, every database is its own SQLite file, and every collection inside it is a real SQLite table.",
            typeof(DataModelPage)),
        new(
            "querying",
            "Querying",
            "Database Engine",
            "Every read, aggregation and search compiles to parameterized SQLite SQL against the collection table. With an API key, collection routes share this short prefix:",
            typeof(QueryingPage)),
        new(
            "realtime",
            "Realtime",
            "Database Engine",
            "TerraScale streams data over Server-Sent Events in two ways:",
            typeof(RealtimePage)),
        new(
            "sdk-dotnet",
            ".NET SDK",
            "SDKs",
            "TerraScale.Sdk is the typed .NET client for TerraScale. It targets .NET 11 with C# 15, and it is Native AOT compatible and trimmable: the SDK uses no reflection unless you opt i...",
            typeof(SdkDotnetPage)),
        new(
            "sdk-typescript",
            "TypeScript SDK",
            "SDKs",
            "@terrascale/sdk is the typed TypeScript client for TerraScale. It has zero runtime dependencies, uses the platform fetch, and runs on Node.js, Bun, Deno, Cloudflare Workers and...",
            typeof(SdkTypeScriptPage)),
        new(
            "sdk-go",
            "Go SDK",
            "SDKs",
            "github.com/TerraScale/terrascale/sdk/go is the typed Go client for TerraScale. It uses only the standard library, has zero runtime dependencies, and builds with CGO_ENABLED=0.",
            typeof(SdkGoPage)),
        new(
            "sdk-rust",
            "Rust SDK",
            "SDKs",
            "terrascale-sdk is the typed, async, panic-free Rust client for TerraScale. It runs on Tokio, uses reqwest with rustls, and returns SdkResult<T> from every fallible call.",
            typeof(SdkRustPage)),
        new(
            "auth-and-billing",
            "Auth & Billing",
            "Platform",
            "Identity, API keys, OAuth and billing all live on terrascale.tech. The same origin serves the web console, the API and the OAuth/OIDC issuer, so there is one session and one bas...",
            typeof(AuthAndBillingPage)),
        new(
            "apps",
            "Apps",
            "Platform",
            "Build a C# app with a live page, a JSON API and private files. Run it locally, deploy a WebAssembly component and roll back a release.",
            typeof(AppsPage)),
        new(
            "files",
            "Files",
            "Platform",
            "Files store binary objects in project-scoped buckets on the same terrascale node as your databases. Every object is hashed with SHA-256 on upload, and keys are validated so they...",
            typeof(FilesPage)),
        new(
            "webhooks",
            "Webhooks",
            "Platform",
            "Webhooks push signed JSON events to your HTTPS endpoint when documents, collections, databases, files, backups, projects or billing change. Managing webhooks needs the owner's s...",
            typeof(WebhooksPage)),
        new(
            "operations",
            "Operations",
            "Platform",
            "Storage tiering, backups and analytics are part of every project. All routes below accept the owner's session or a project API key. Reads need the read scope; evict, hydrate and...",
            typeof(OperationsPage)),
        new(
            "architecture",
            "Architecture & Configuration",
            "Architecture",
            "TerraScale v0 ships as one .NET 11 JIT application, terrascale. The same process serves the web console, the documentation, the REST API, auth and OAuth/OIDC, files, billing, re...",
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
