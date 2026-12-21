using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.OpenApi;

namespace TerraScale.Endpoints;

public sealed class EndpointOptions
{
    public const string DefaultDescription = """
        ![TerraScale](/assets/logo-terrascale-principal.svg)

        Multi-region document database with typed fields, real foreign keys, live reactive queries, object storage, webhooks, auth, and billing in one binary. This reference documents every public HTTP endpoint served by this node.

        [![.NET](/assets/language-icons/dotnet.svg) .NET SDK `C# 15`](/docs/sdk-dotnet) [![TypeScript](/assets/language-icons/typescript.svg) TypeScript SDK `React`](/docs/sdk-typescript) [![Go](/assets/language-icons/go.svg) Go SDK `iter.Seq2`](/docs/sdk-go) [![Rust](/assets/language-icons/rust.svg) Rust SDK `Tokio`](/docs/sdk-rust)

        [![São Paulo](/assets/flags/br.svg) `GRU` São Paulo](/docs/architecture#selectable-database-regions) [![Frankfurt](/assets/flags/de.svg) `FRA` Frankfurt](/docs/architecture#selectable-database-regions) [![San Francisco Bay Area](/assets/flags/us.svg) `SJC` Bay Area](/docs/architecture#selectable-database-regions) [![Ashburn, Virginia](/assets/flags/us.svg) `IAD` Virginia](/docs/architecture#selectable-database-regions)

        ## Authentication

        Send `Authorization: Bearer <token>` on every protected request.

        - **API keys** (`ts_key_...`) belong to a single project. Use them with the short routes such as `/databases/...`, `/buckets/...`, `/webhooks/...`, `/events`, `/analytics`, `/metrics/summary`, `/usage` and `/audit`; the project is inferred from the key.
        - **User session tokens** (`ts_sess_...`, issued by `/auth/login`, `/auth/register`, and social or passkey sign-in) act for a user across all of their projects. Use them with the project-scoped routes under `/projects/{projectId}/...` (browser sessions also authenticate via the `ts_session` cookie).
        - **OAuth access tokens** (issued by `/oauth/token`) authenticate `/oauth/userinfo` only and cannot call `/projects/{projectId}/...` or short data routes.

        Every short route has a project-scoped twin with the same request and response contract.

        ## Causal consistency

        Responses carry an `X-TerraScale-Bookmark` header. Send the latest bookmark back on the next request as `X-TerraScale-Bookmark` to read your own writes on any node or region.

        ## Request IDs

        Every response carries an `X-Request-ID` header. Include it when you report a problem.
        """;

    public string Title { get; set; } = "TerraScale API";

    public string Version { get; set; } = "terrascale";

    public string ApiVersion { get; set; } = "1.0";

    public string? Description { get; set; } = DefaultDescription;

    public string? ServerUrl { get; set; }

    public string PublicUrl { get; set; } = "https://terrascale.tech";

    public string OpenApiRoute { get; set; } = "/openapi/{documentName}.json";

    public string? OpenApiAliasRoute { get; set; } = "/openapi.json";

    public string ScalarRoute { get; set; } = "/api/docs";

    public string? FaviconUrl { get; set; } = "/assets/logo.svg";

    public Func<HttpContext, CancellationToken, ValueTask<string>>? RenderScalarHeadAsync { get; set; }

    public Func<HttpContext, CancellationToken, ValueTask<string>>? RenderScalarHeaderAsync { get; set; }

    public IList<OpenApiTag> Tags { get; } = DefaultTags();

    public Func<ApiDescription, bool>? ShouldIncludeInOpenApi { get; set; }

    public bool DocsEnabled { get; set; } = DocsEnabledFromEnvironment();

    public static bool DocsEnabledFromEnvironment() =>
        Environment.GetEnvironmentVariable("TS_DOCS_ENABLED")?.Trim() is not { } raw
        || !(raw.Equals("false", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("0", StringComparison.Ordinal)
            || raw.Equals("no", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("off", StringComparison.OrdinalIgnoreCase));

    internal EndpointResponseRegistry Responses { get; } = new();

    public EndpointOptions MapResponse<TCase>(
        Func<HttpContext, TCase, IResult> map,
        int statusCode,
        Type? bodyType = null,
        string? contentType = null)
    {
        Responses.Map(map, statusCode, bodyType, contentType);
        return this;
    }

    public EndpointOptions MapResponse<TCase>(
        Func<TCase, IResult> map,
        int statusCode,
        Type? bodyType = null,
        string? contentType = null)
    {
        Responses.Map(map, statusCode, bodyType, contentType);
        return this;
    }

    public EndpointOptions MapResponse<TCase>()
        where TCase : IEndpointResponse<TCase>
    {
        Responses.Map<TCase>();
        return this;
    }

    public EndpointOptions RegisterTerraScaleStandardResponses()
    {
        Responses.RegisterTerraScaleStandardResponses();
        return this;
    }

    private static List<OpenApiTag> DefaultTags() =>
    [
        Tag("Auth", "Register, sign in, manage the signed-in user and their sessions. Sign-in issues the user session tokens used with project-scoped routes."),
        Tag("Projects", "Create and manage projects and their API keys."),
        Tag("Team", "Invite collaborators, manage project roles and preview or revoke member credentials."),
        Tag("Databases", "Create, inspect and delete document databases."),
        Tag("Tenancy", "Configure tenant types, provision isolated tenant databases and resolve personal databases."),
        Tag("Schema templates", "Publish immutable schema versions and roll them out across project or tenant databases."),
        Tag("Collections", "Define schema-full collections with fields, indexes and relations."),
        Tag("Documents", "Create, read, update, query, search, aggregate and bulk-edit documents."),
        Tag("Transactions", "Apply several document writes atomically."),
        Tag("Realtime", "Stream live reactive query diffs and change events over Server-Sent Events (including Datastar signal output)."),
        Tag("Files", "Create buckets and store, list, read and delete objects."),
        Tag("Storage", "Inspect a database's storage tier and evict it to or hydrate it from object storage."),
        Tag("Backups", "Create, list, download, restore and delete database backups."),
        Tag("Apps", "Deploy, invoke, inspect logs and roll back WebAssembly hosted apps."),
        Tag("App domains", "Bind custom hosts and path prefixes to hosted apps and verify DNS ownership."),
        Tag("Containers", "Inspect approved container services, request releases or rollbacks and read usage."),
        Tag("Webhooks", "Subscribe to project events, then inspect, test and redeliver webhook deliveries."),
        Tag("Analytics", "Read project request analytics and metrics summaries."),
        Tag("Audit", "Inspect security-relevant project audit events."),
        Tag("Billing", "Plans, subscriptions, checkout, the customer portal and usage."),
        Tag("OAuth", "OAuth 2.0 and OpenID Connect provider endpoints and per-project OAuth clients."),
        Tag("Console preferences", "Persist per-user console navigation pins, recents and saved database views."),
        Tag("Discovery", "Discover this node, its region, live regions and service URLs."),
        Tag("Health", "Liveness and readiness probes."),
    ];

    private static OpenApiTag Tag(string name, string description) => new() { Name = name, Description = description };
}
