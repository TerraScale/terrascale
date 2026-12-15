using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed partial record DatabasesModel
{
    public ProvisioningIssuePage? Issues { get; private init; }

    public DashboardError? IssuesError { get; private init; }

    public string? IssueCursor { get; private init; }

    public IReadOnlyDictionary<string, DatabaseDirectoryEntry> ShortcutTargets { get; private init; } =
        new Dictionary<string, DatabaseDirectoryEntry>(StringComparer.Ordinal);

    internal async Task<DatabasesModel> WithDirectoryDetailsAsync(TerraScaleClient sdk, WorkspaceView view, CancellationToken ct)
    {
        if (!Tenancy.Readable || ProjectId.Length == 0)
        {
            return this;
        }

        if (Content is TenantListing)
        {
            var cursor = DatabaseTargets.CursorOf(view["issueCursor"]);
            return await sdk.Tenancy(ProjectId).ListProvisioningIssuesAsync(new PageOptions(10, cursor), ct) switch
            {
                ProvisioningIssuePage page => this with { Issues = page, IssueCursor = cursor },
                ApiFailure failure => this with { IssuesError = DashboardErrorMapper.Map(failure), IssueCursor = cursor },
            };
        }

        if (Content is not StandardListing || Query.Search.Length > 0 || !Query.IsFirstPage)
        {
            return this;
        }

        var handles = Preferences.Pins.Concat(Preferences.Recents)
            .Where(static item => item.TenantDatabase)
            .Select(static item => item.Database)
            .Distinct(StringComparer.Ordinal)
            .Take(32)
            .ToArray();
        if (handles.Length == 0)
        {
            return this;
        }

        return await sdk.Tenancy(ProjectId).ResolveDatabasesAsync(handles, ct) switch
        {
            DatabaseDirectoryPage page => this with
            {
                ShortcutTargets = page.Items.ToDictionary(static entry => entry.Database.Name, StringComparer.Ordinal),
            },
            ApiFailure => this,
        };
    }
}
