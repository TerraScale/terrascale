using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Cache;

public sealed class AppCachePurgeCall(AppResponseCache cache)
{
    public HostCallResult Handle(AppInvocation invocation, HostRequest request)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);

        if (request.Meta.ValueKind != JsonValueKind.Object)
        {
            return HostFailure.Invalid("Request metadata must be an object.");
        }

        string? tenant = null;
        if (invocation.Manifest.Tenancy is { Required: true })
        {
            tenant = invocation.Tenant?.Id is { Length: > 0 } currentId
                ? currentId
                : invocation.SelectedTenant is { Length: > 0 } selectedId
                    ? selectedId
                    : null;
            if (tenant is null)
            {
                return HostFailure.Forbidden("A tenant is required to purge cache.");
            }
        }

        if (!TryReadStringArray(request.Meta, "tags", cache.Options.MaxPurgeItems, out var tags, out var tagsError))
        {
            return HostFailure.Invalid(tagsError!);
        }

        if (!TryReadStringArray(request.Meta, "paths", cache.Options.MaxPurgeItems, out var paths, out var pathsError))
        {
            return HostFailure.Invalid(pathsError!);
        }

        return cache.Purge(invocation.Key, tags, paths, tenant) switch
        {
            AppCachePurged purged => new HostAnswer(
                JsonSerializer.SerializeToElement(new { delivered = "accepted", purged = purged.Entries }, HostingJson.Options)),
            AppCachePurgeRejected rejected => HostFailure.Invalid(rejected.Message),
        };
    }

    private static bool TryReadStringArray(
        JsonElement meta,
        string propertyName,
        int maxItems,
        out List<string>? values,
        out string? error)
    {
        values = null;
        error = null;
        if (!meta.TryGetProperty(propertyName, out var element) || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            error = $"{propertyName} must be an array of strings.";
            return false;
        }

        var list = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } str)
            {
                error = $"{propertyName} must contain only strings.";
                return false;
            }

            if (list.Count >= maxItems)
            {
                error = $"At most {maxItems} tags and paths can be purged per request.";
                return false;
            }

            list.Add(str);
        }

        values = list;
        return true;
    }
}
