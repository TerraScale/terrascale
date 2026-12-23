using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public readonly record struct DirectoryTab(string View, string Label, string Icon, CollectionCount? Count, CountNoun Noun, string? CountTitle);

public sealed record DirectoryCrumbs(string ListLabel, string ListHref, string TenantsLabel, string TenantsHref, string? TenantHref);

public sealed partial record DatabasesModel
{
    public bool IsPlatform { get; init; }

    public bool CanCreateDatabase { get; init; } = true;

    public string StandardLabel => IsPlatform ? "Shared" : "Databases";

    public string TenantsLabel => IsPlatform ? "People & projects" : "Tenants";

    public string TenantNoun => IsPlatform ? "person or project" : "tenant";

    private static readonly CountNoun StandardNoun = new("standard database", "standard databases");

    private static readonly CountNoun SharedNoun = new("shared database", "shared databases");

    private static readonly CountNoun CustomerNoun = new("tenant", "tenants");

    private static readonly CountNoun PersonOrProjectNoun = new("person or project", "people and projects");

    private static readonly CountNoun SchemaVersionNoun = new("schema version", "schema versions");

    public IReadOnlyList<DirectoryTab> Tabs
    {
        get
        {
            var tabs = new List<DirectoryTab>(3)
            {
                new(DatabasesViews.Standard, StandardLabel, "Database", CollectionCounts.Of(Capacity.Standard), IsPlatform ? SharedNoun : StandardNoun, Capacity.Standard is { } standard ? Plural(standard, IsPlatform ? "shared database" : "standard database") : null),
            };
            if (ShowTenants)
            {
                tabs.Add(new DirectoryTab(
                    DatabasesViews.Tenants,
                    TenantsLabel,
                    "Users",
                    CollectionCounts.Of(Capacity.Tenants),
                    IsPlatform ? PersonOrProjectNoun : CustomerNoun,
                    IsPlatform ? PersonalTitle : Capacity.Tenants is { } tenants ? Plural(tenants, "tenant") : null));
            }

            if (!IsPlatform && (Tenancy.Readable || View == DatabasesViews.Schemas))
            {
                tabs.Add(new DirectoryTab(DatabasesViews.Schemas, "Schema versions", "Layers", null, SchemaVersionNoun, null));
            }

            return tabs;
        }
    }

    public string? PersonalTitle => (Capacity.People, Capacity.Personal) switch
    {
        ({ } people, { } personal) when Capacity.TenantDatabases is { } total && total > personal =>
            $"{Plural(personal, "personal database")} · {Plural(total - personal, "project database")}",
        ({ } people, { } personal) => $"{Plural(people, "person", "people")} · {Plural(personal, "personal database")}",
        ({ } people, null) => Plural(people, "person", "people"),
        _ => null,
    };

    public string ListingUrl(DatabasesQuery query) => DatabasesRoutes.ListingUrl(ProjectId, query);

    public string ListingFragmentUrl(DatabasesQuery query) => DatabasesRoutes.ListingFragmentUrl(ProjectId, query);

    public string PageUrl(string? cursor) => ListingUrl(Query.Page(cursor));

    public string PageFragmentUrl(string? cursor) => ListingFragmentUrl(Query.Page(cursor));

    public string Here => Query.Directory().Encode();

    public string OpenUrl(DirectoryRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return WorkspaceExpressions.WithQuery(
            DatabasesRoutes.SelectUrl(ProjectId, row.Name, null, row.Binding?.TenantId),
            (DatabasesRoutes.BackField, Here));
    }

    public string TenantUrl(TenantInfo tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return WorkspaceExpressions.WithQuery(DatabasesRoutes.TenantsUrl(ProjectId, tenant.Id), (DatabasesRoutes.BackField, Here));
    }

    public string TenantsListUrl(string? type = null, bool acrossTenants = false, string? search = null) =>
        ListingUrl(new DatabasesQuery(DatabasesViews.Tenants, string.Empty, string.Empty, search ?? string.Empty, string.Empty, string.Empty, DatabasesRoutes.DefaultRange)
        {
            ExplicitView = true,
            Type = type ?? string.Empty,
            AcrossTenants = acrossTenants,
        });

    public DirectoryCrumbs Crumbs(string? tenantId)
    {
        var back = Query.Return;
        var outer = back?.Return;
        var listHref = back is { View: DatabasesViews.Standard } standard ? ListingUrl(standard) : DatabasesRoutes.ListUrl(ProjectId);
        var tenantsHref = TenantsHrefOf(back) ?? TenantsHrefOf(outer) ?? DatabasesRoutes.TenantsUrl(ProjectId);
        string? tenantHref = tenantId is not { Length: > 0 } id
            ? null
            : back is { View: DatabasesViews.Tenants, Tenant.Length: > 0 } tenantPage && string.Equals(tenantPage.Tenant, id, StringComparison.Ordinal)
                ? ListingUrl(tenantPage with { Overview = true })
                : DatabasesRoutes.TenantOverviewUrl(ProjectId, id);
        return new DirectoryCrumbs("Databases", listHref, TenantsLabel, tenantsHref, tenantHref);
    }

    private string? TenantsHrefOf(DatabasesQuery? query) =>
        query is { View: DatabasesViews.Tenants, Tenant.Length: 0 } list ? ListingUrl(list) : null;

    private static string Plural(long count, string noun, string? plural = null) =>
        count == 1 ? $"1 {noun}" : $"{DashboardFormat.Count(count)} {plural ?? noun + "s"}";
}
