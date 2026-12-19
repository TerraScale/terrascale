using System.Text.Json;

namespace TerraScale.Dashboard.Pages.Containers.Models;

internal static class ContainerJson
{
    internal static IReadOnlyList<ContainerServiceView>? Services(JsonElement body) => Read(body, static root =>
    {
        var items = root.GetProperty("services");
        var services = new List<ContainerServiceView>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            services.Add(item.TryGetProperty("releases", out var releases) && releases.ValueKind == JsonValueKind.Array
                ? DetailOf(item)
                : Service(item, []));
        }

        return (IReadOnlyList<ContainerServiceView>)services;
    });

    internal static ContainerServiceView? Detail(JsonElement body) => Read(body, static root => DetailOf(root));

    internal static ContainerReleaseAcceptedView? Accepted(JsonElement body) => Read(body, static root =>
        new ContainerReleaseAcceptedView(
            DetailOf(root.GetProperty("service")),
            root.GetProperty("version").GetInt64(),
            root.GetProperty("replayed").GetBoolean()));

    internal static ContainerUsageView? Usage(JsonElement body) => Read(body, static root =>
    {
        var hours = new List<ContainerUsageHourView>();
        foreach (var hour in root.GetProperty("hours").EnumerateArray())
        {
            hours.Add(new ContainerUsageHourView(
                hour.GetProperty("hour").GetDateTimeOffset(),
                hour.GetProperty("state").GetString() ?? ContainerUsageHourStates.Missing,
                hour.GetProperty("containers").GetInt32(),
                hour.GetProperty("unattributedUsage").GetBoolean(),
                hour.GetProperty("attributionConflicts").GetInt32()));
        }

        var coverage = root.GetProperty("coverage");
        return new ContainerUsageView(
            root.GetProperty("from").GetDateTimeOffset(),
            root.GetProperty("to").GetDateTimeOffset(),
            Amounts(root.GetProperty("totals")),
            Amounts(root.GetProperty("finalTotals")),
            new ContainerUsageCoverageView(
                coverage.GetProperty("hours").GetInt32(),
                coverage.GetProperty("finalHours").GetInt32(),
                coverage.GetProperty("provisionalHours").GetInt32(),
                coverage.GetProperty("missingHours").GetInt32(),
                coverage.GetProperty("complete").GetBoolean(),
                coverage.GetProperty("hasGaps").GetBoolean(),
                coverage.GetProperty("hasUnmeteredNetwork").GetBoolean(),
                coverage.GetProperty("hasUnattributedUsage").GetBoolean(),
                coverage.GetProperty("hasAttributionConflicts").GetBoolean(),
                coverage.GetProperty("sourceFiles").GetInt32(),
                coverage.GetProperty("rejectedSourceFiles").GetInt32()),
            Estimate(root),
            hours);
    });

    private static ContainerServiceView DetailOf(JsonElement root)
    {
        var releases = new List<ContainerReleaseView>();
        foreach (var item in root.GetProperty("releases").EnumerateArray())
        {
            releases.Add(Release(item));
        }

        return Service(root, releases) with { HistoryLoaded = true, Registry = Registry(root) };
    }

    private static ContainerServiceView Service(JsonElement item, IReadOnlyList<ContainerReleaseView> releases) =>
        new(
            Text(item, "service"),
            Text(item, "region"),
            Text(item, "repository"),
            item.GetProperty("version").GetInt64(),
            OptionalRelease(item, "requested"),
            OptionalRelease(item, "active"),
            Text(item, "rollout"),
            releases)
        {
            Digests = item.TryGetProperty("digests", out var digests) && digests.ValueKind != JsonValueKind.Null
                ? digests.EnumerateArray().Select(static digest => digest.GetString() ?? throw new FormatException("digests")).ToArray()
                : null,
        };

    private static ContainerRegistryView? Registry(JsonElement root)
    {
        if (!root.TryGetProperty("registry", out var registry) || registry.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            var tags = new List<ContainerRegistryTagView>();
            foreach (var tag in registry.GetProperty("tags").EnumerateArray())
            {
                tags.Add(new ContainerRegistryTagView(Text(tag, "tag"), Text(tag, "digest"), tag.GetProperty("sizeBytes").GetInt64()));
            }

            return new ContainerRegistryView(
                Text(registry, "repository"),
                registry.GetProperty("storedBytes").GetInt64(),
                registry.TryGetProperty("limitBytes", out var limit) && limit.ValueKind == JsonValueKind.Number ? limit.GetInt64() : null,
                tags);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static ContainerReleaseView? OptionalRelease(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? Release(value) : null;

    private static ContainerReleaseView Release(JsonElement item) =>
        new(
            item.GetProperty("version").GetInt64(),
            Text(item, "image"),
            Text(item, "kind"),
            item.TryGetProperty("rollbackOf", out var rollbackOf) && rollbackOf.ValueKind == JsonValueKind.Number ? rollbackOf.GetInt64() : null,
            item.GetProperty("requestedAt").GetDateTimeOffset(),
            Text(item, "state"),
            item.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String ? detail.GetString() : null,
            item.TryGetProperty("observedAt", out var observed) && observed.ValueKind == JsonValueKind.String ? observed.GetDateTimeOffset() : null);

    private static ContainerUsageAmountsView Amounts(JsonElement item) =>
        new(
            item.GetProperty("cpuNanos").GetInt64(),
            item.GetProperty("memoryByteSeconds").GetInt64(),
            item.GetProperty("netTxBytes").GetInt64(),
            item.GetProperty("netRxBytes").GetInt64(),
            item.GetProperty("coveredMs").GetInt64(),
            item.GetProperty("gapMs").GetInt64(),
            item.GetProperty("netUnmeteredMs").GetInt64(),
            item.GetProperty("samples").GetInt64(),
            item.GetProperty("resets").GetInt64(),
            item.GetProperty("baselines").GetInt64());

    private static ContainerUsageEstimateView? Estimate(JsonElement root)
    {
        if (!root.TryGetProperty("estimate", out var estimate) || estimate.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var rates = estimate.GetProperty("rates");
        return new ContainerUsageEstimateView(
            Text(estimate, "currency"),
            new ContainerUsageRatesView(
                Text(rates, "cpuCoreHour"),
                Text(rates, "memoryGibHour"),
                Text(rates, "networkEgressGib"),
                Text(rates, "networkIngressGib")),
            Text(estimate, "finalAmount"),
            Text(estimate, "provisionalAmount"),
            Text(estimate, "totalAmount"),
            estimate.GetProperty("complete").GetBoolean(),
            estimate.GetProperty("charged").GetBoolean());
    }

    private static string Text(JsonElement item, string name) =>
        item.GetProperty(name).GetString() ?? throw new FormatException(name);

    private static T? Read<T>(JsonElement body, Func<JsonElement, T> read) where T : class
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return read(body);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
