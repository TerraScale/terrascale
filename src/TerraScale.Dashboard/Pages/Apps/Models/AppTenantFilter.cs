using System.Text.Json;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppTenantFilter(string? Id, IReadOnlyList<TenantInfo> Items, bool AllowId)
{
    public static async Task<AppTenantFilter?> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        if (AppsTabModel.ActiveRelease(context.App)?.Manifest is not { ValueKind: JsonValueKind.Object } manifest
            || !manifest.TryGetProperty("tenancy", out var tenancy) || tenancy.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var id = context.View["tenantId"]?.Trim() is { Length: > 0 and <= 128 } value ? value : null;
        var directory = context.Client.Tenancy(context.ProjectId);
        var result = await directory.ListTenantsAsync(new TenantDirectoryQuery(Limit: 100), cancellationToken);
        var items = result switch
        {
            TenantListResponse page => page.Items.ToList(),
            ApiFailure => new List<TenantInfo>(),
        };
        if (id is not null && items.All(item => item.Id != id)
            && await directory.GetTenantAsync(id, cancellationToken) is TenantInfo selected)
        {
            items.Add(selected);
        }

        return new AppTenantFilter(id, items, result is ApiFailure or TenantListResponse { NextCursor.Length: > 0 } || items.Count == 0);
    }
}
