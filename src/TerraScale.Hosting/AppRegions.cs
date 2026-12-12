using Microsoft.AspNetCore.Http;

namespace TerraScale.Hosting;

public sealed record AppRegionMember(string Region, string Node, bool Reachable = true);
public sealed record AppPlan(AppPlacement? Placement, string? WriterNode);
public readonly union AppPlanResult(AppPlan, HostingError);
public delegate ValueTask<AppRecordResult> PublishFirstRelease(AppKey key, AppRelease release, byte[] package, string? writerNode, CancellationToken ct);
public delegate ValueTask<bool> PullAppRelease(AppKey key, string version, string? writerNode, CancellationToken ct);
public delegate Task ForwardAppRequest(HttpContext context, AppRecord record);

public sealed class AppRegions(string region, string node, Func<IReadOnlyList<AppRegionMember>> members)
{
    public const string RegionHeader = "X-App-Region";
    public const string PrimaryHeader = "X-App-Primary-Region";
    public const string RegionsHeader = "X-TerraScale-Regions";
    public const string WriterRequired = "app_primary_required";

    public static AppRegions Local { get; } = new("local", "local-1", static () => [new("local", "local-1")]);
    public string Region { get; } = region.Trim().ToLowerInvariant();
    public string Node { get; } = node;

    public static bool Equivalent(AppPlacement? left, AppPlacement? right) =>
        left is null ? right is null : right is not null && left.PrimaryRegion == right.PrimaryRegion
            && left.Regions.SequenceEqual(right.Regions, StringComparer.Ordinal);

    internal static bool Valid(AppPlacement? placement, string? writer)
    {
        if (placement is null)
        {
            return writer is null;
        }
        if (string.IsNullOrWhiteSpace(writer) || writer.Length > 256
            || placement.Regions is not { Count: > 0 and <= 64 }
            || !ValidRegion(placement.PrimaryRegion))
        {
            return false;
        }
        string? last = null;
        foreach (var entry in placement.Regions)
        {
            if (!ValidRegion(entry) || string.CompareOrdinal(last, entry) >= 0)
            {
                return false;
            }
            last = entry;
        }
        return placement.Regions.Contains(placement.PrimaryRegion, StringComparer.Ordinal);
    }

    private static bool ValidRegion(string? value) => value is { Length: > 0 and <= 63 }
        && value[0] != '-' && value[^1] != '-'
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    public static HostingError Unavailable(AppPlacement placement) =>
        new(503, "app_primary_unavailable", "The application's primary region is unavailable.") { RoutingHint = placement };

    public AppPlanResult Resolve(AppRecord? current, AppPlacement? requested) =>
        Route(current, requested) switch
        {
            AppPlan { Placement: { } placement } when current is null && Region == placement.PrimaryRegion =>
                Check(placement, Node, true),
            AppPlan plan => Check(plan.Placement, plan.WriterNode, true),
            HostingError error => error,
        };

    public AppPlanResult Route(AppRecord? current, AppPlacement? requested)
    {
        AppPlacement? placement = current?.Placement;
        var registry = members();
        if (requested is not null)
        {
            if (requested.Regions is not { Count: > 0 and <= 64 } || string.IsNullOrWhiteSpace(requested.PrimaryRegion))
            {
                return HostingError.Invalid("Provide a primary region and 1–64 regions.");
            }
            var selected = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var entry in requested.Regions)
            {
                var normalized = entry?.Trim().ToLowerInvariant();
                if (normalized is null || !ValidRegion(normalized) || !selected.Add(normalized))
                {
                    return HostingError.Invalid("Use distinct, non-empty region names.");
                }
            }
            var primary = requested.PrimaryRegion.Trim().ToLowerInvariant();
            if (!selected.Contains(primary))
            {
                return HostingError.Invalid("Include the primary region in the selected regions.");
            }
            placement = new AppPlacement([.. selected], primary);
            if (current is not null && !Equivalent(current.Placement, placement))
            {
                return new HostingError(409, "app_placement_changed", "An existing application keeps its original region placement.");
            }
        }
        if (placement is null)
        {
            if (registry.Count <= 1)
            {
                return new AppPlan(null, null);
            }
            if (current is not null)
            {
                return new HostingError(503, "app_placement_required", "Redeploy this application with a region placement before writing in a multi-region cluster.");
            }
            var all = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var member in registry)
            {
                if (ValidRegion(member.Region))
                {
                    all.Add(member.Region);
                }
            }
            if (!ValidRegion(Region) || !all.Contains(Region))
            {
                return HostingError.Invalid("Configure a valid primary region for multi-region applications.");
            }
            placement = new AppPlacement([.. all], Region);
        }

        var writer = current?.WriterNode;
        if (current is null)
        {
            if (!Known(placement, registry))
            {
                return HostingError.Invalid("Select only configured application regions.");
            }
            writer = FirstWriter(placement, registry);
        }
        if (!Valid(placement, writer))
        {
            return Unavailable(placement);
        }

        return new AppPlan(placement, writer);
    }

    private static bool Known(AppPlacement placement, IReadOnlyList<AppRegionMember> registry) =>
        placement.Regions.All(r => registry.Any(m => m.Region == r));

    private static string? FirstWriter(AppPlacement placement, IReadOnlyList<AppRegionMember> registry) =>
        registry.Where(m => m.Region == placement.PrimaryRegion && m.Reachable).Select(m => m.Node).Min(StringComparer.Ordinal);

    public bool AcceptsPublication(AppPlacement? placement, string sourceNode)
    {
        var registry = members();
        if (placement is null)
        {
            return registry.Count <= 1;
        }
        return Valid(placement, sourceNode) && Known(placement, registry)
            && registry.Any(m => m.Region == placement.PrimaryRegion && m.Node == sourceNode);
    }

    internal HostingError? Denied(AppRecord record, bool write)
    {
        ArgumentNullException.ThrowIfNull(record);
        return Check(record.Placement, record.WriterNode, write) switch
        {
            AppPlan => null,
            HostingError error => error,
        };
    }

    private AppPlanResult Check(AppPlacement? placement, string? writer, bool write)
    {
        if (placement is null)
        {
            if (write && members().Count > 1)
            {
                return new HostingError(503, "app_placement_required", "Redeploy this application with a region placement before writing in a multi-region cluster.");
            }
            return new AppPlan(placement, writer);
        }
        if (!placement.Regions.Contains(Region, StringComparer.Ordinal))
        {
            return new HostingError(503, "app_region_excluded", "This application does not run in the current region.")
            {
                RoutingHint = placement,
            };
        }
        if (write && (Region != placement.PrimaryRegion || Node != writer))
        {
            return new HostingError(503, WriterRequired, "Send this request to the application's primary writer.")
            {
                RoutingHint = placement,
            };
        }
        return new AppPlan(placement, writer);
    }

    public void ApplyHeaders(HttpResponse response, AppPlacement? placement)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (ValidRegion(Region))
        {
            response.Headers[RegionHeader] = Region;
        }
        if (placement is not null)
        {
            response.Headers[PrimaryHeader] = placement.PrimaryRegion;
            response.Headers[RegionsHeader] = string.Join(',', placement.Regions);
        }
    }
}
