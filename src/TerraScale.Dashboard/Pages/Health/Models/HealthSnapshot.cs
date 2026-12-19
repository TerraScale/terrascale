using System.Globalization;

namespace TerraScale.Dashboard.Pages.Health.Models;

public sealed record HealthCheckItem(
    string Name,
    string? Target,
    string StatusLabel,
    string StatusTone,
    double? LatencyMs,
    string? Detail,
    string? Id = null);

public sealed record HealthSnapshot(
    bool Available,
    bool Limited,
    string RegionCode,
    string RegionName,
    DateTimeOffset CheckedAt,
    double? AverageLatencyMs,
    IReadOnlyList<HealthCheckItem> Checks,
    IReadOnlyList<HealthCheckItem> Regions,
    IReadOnlyList<string> Warnings,
    DiscoveryLimits? Limits,
    DashboardError? Error)
{
    public string StatusLabel =>
        Limited ? "Limited availability" : Available ? "Operational" : "Service unreachable";

    public string HeroHeadline =>
        Limited ? "Limited availability" : Available ? "All systems operational" : "Service unreachable";

    public string StatusTone =>
        Available && !Limited ? DashboardTones.Ok : Available ? DashboardTones.Warn : DashboardTones.Danger;

    public string StatusSummary =>
        Limited
            ? "Core traffic is serving, but one or more platform subsystems reported degraded availability."
            : Available
                ? "Readiness probes are succeeding and TerraScale is accepting requests."
                : Error?.Message ?? "Readiness probes could not confirm service availability.";

    public int HealthyChecksCount => Checks.Count(static item => string.Equals(item.StatusTone, DashboardTones.Ok, StringComparison.Ordinal));

    public int TotalChecksCount => Checks.Count(static item => !string.Equals(item.StatusTone, DashboardTones.Muted, StringComparison.Ordinal));

    public int HealthyRegionsCount => Regions.Count(static item => string.Equals(item.StatusTone, DashboardTones.Ok, StringComparison.Ordinal));

    public int TotalRegionsCount => Regions.Count;

    public string ChecksRatio =>
        string.Create(CultureInfo.InvariantCulture, $"{HealthyChecksCount} / {TotalChecksCount}");

    public string RegionsRatio =>
        string.Create(CultureInfo.InvariantCulture, $"{HealthyRegionsCount} / {TotalRegionsCount}");

    public string LatencyText =>
        AverageLatencyMs is { } ms && double.IsFinite(ms)
            ? ms < 1d
                ? string.Create(CultureInfo.InvariantCulture, $"{ms:0.0} ms")
                : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(ms):0} ms")
            : "—";

    public static async Task<HealthSnapshot> CaptureAsync(
        TerraScaleClient client,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);

        var readinessTask = ProbeReadinessAsync(client, clock, cancellationToken);
        var discoveryTask = ProbeDiscoveryAsync(client, clock, cancellationToken);
        await Task.WhenAll(readinessTask, discoveryTask);

        var (readinessOutcome, readinessMs) = await readinessTask;
        var (discoveryOutcome, discoveryMs) = await discoveryTask;
        var checkedAt = clock.GetUtcNow();

        var (available, limited, readinessRegion, readinessError, readinessCheck) = readinessOutcome switch
        {
            HealthResponse response => BuildReadinessState(response, readinessMs),
            ApiFailure failure => BuildReadinessFailure(failure, readinessMs),
        };

        var (discovery, discoveryError, discoveryCheck) = discoveryOutcome switch
        {
            DiscoveryResponse response => BuildDiscoveryState(response, discoveryMs),
            ApiFailure failure => BuildDiscoveryFailure(failure, discoveryMs),
        };

        var effectiveLimited = available && (limited || discoveryError is not null);
        var regionCode = !string.IsNullOrWhiteSpace(readinessRegion)
            ? readinessRegion
            : discovery?.Region ?? string.Empty;
        var regionMeta = RegionCatalog.Resolve(regionCode);

        var checks = new List<HealthCheckItem> { readinessCheck, discoveryCheck };
        if (discovery?.Capabilities is { } capabilities)
        {
            AppendCapabilities(checks, capabilities);
        }

        var regions = BuildRegionChecks(discovery, regionMeta);
        IReadOnlyList<string> warnings = discovery?.Warnings is { Count: > 0 } items
            ? items.Where(static item => !string.IsNullOrWhiteSpace(item)).ToList()
            : [];
        var averageMs = ComputeAverageLatency(
            readinessOutcome is HealthResponse ? readinessMs : null,
            discoveryOutcome is DiscoveryResponse ? discoveryMs : null);

        return new HealthSnapshot(
            available,
            effectiveLimited,
            regionMeta.Code,
            regionMeta.Name,
            checkedAt,
            averageMs,
            checks,
            regions,
            warnings,
            discovery?.Capabilities?.Limits,
            readinessError ?? discoveryError);
    }

    private static (bool Available, bool Limited, string Region, DashboardError? Error, HealthCheckItem Check) BuildReadinessState(
        HealthResponse response,
        double latencyMs)
    {
        var available = string.Equals(response.Status, "ready", StringComparison.OrdinalIgnoreCase);
        var limited = response.Limited;
        var label = limited ? "Limited" : available ? "Operational" : "Unavailable";
        var tone = available && !limited ? DashboardTones.Ok : available ? DashboardTones.Warn : DashboardTones.Danger;
        var detail = limited
            ? "Serving requests with limited capacity."
            : available
                ? "Ready to receive requests."
                : $"Reported status: {response.Status}";

        return (
            available,
            limited,
            response.Region,
            null,
            new HealthCheckItem("Readiness API", "/ready", label, tone, latencyMs, detail, "health-check-ready"));
    }

    private static (bool Available, bool Limited, string Region, DashboardError? Error, HealthCheckItem Check) BuildReadinessFailure(
        ApiFailure failure,
        double latencyMs)
    {
        var error = DashboardErrorMapper.Map(failure);
        return (
            false,
            false,
            string.Empty,
            error,
            new HealthCheckItem("Readiness API", "/ready", "Unreachable", DashboardTones.Danger, latencyMs, error.Message, "health-check-ready"));
    }

    private static (DiscoveryResponse? Discovery, DashboardError? Error, HealthCheckItem Check) BuildDiscoveryState(
        DiscoveryResponse response,
        double latencyMs) =>
        (
            response,
            null,
            new HealthCheckItem(
                "Discovery API",
                "/discovery",
                "Operational",
                DashboardTones.Ok,
                latencyMs,
                "Topology and capability metadata loaded.",
                "health-check-discovery"));

    private static (DiscoveryResponse? Discovery, DashboardError? Error, HealthCheckItem Check) BuildDiscoveryFailure(
        ApiFailure failure,
        double latencyMs)
    {
        var error = DashboardErrorMapper.Map(failure);
        return (
            null,
            error,
            new HealthCheckItem("Discovery API", "/discovery", "Unavailable", DashboardTones.Warn, latencyMs, error.Message, "health-check-discovery"));
    }

    private static async Task<(GetReadinessOutcome Outcome, double LatencyMs)> ProbeReadinessAsync(
        TerraScaleClient client,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        var outcome = await client.Discovery.GetReadinessAsync(cancellationToken);
        return (outcome, clock.GetElapsedTime(started).TotalMilliseconds);
    }

    private static async Task<(GetDiscoveryOutcome Outcome, double LatencyMs)> ProbeDiscoveryAsync(
        TerraScaleClient client,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        var outcome = await client.Discovery.GetDiscoveryAsync(cancellationToken);
        return (outcome, clock.GetElapsedTime(started).TotalMilliseconds);
    }

    private static double? ComputeAverageLatency(double? firstMs, double? secondMs) =>
        (firstMs, secondMs) switch
        {
            ({ } first, { } second) => (first + second) / 2d,
            ({ } only, null) => only,
            (null, { } only) => only,
            (null, null) => null,
        };

    private static void AppendCapabilities(List<HealthCheckItem> checks, DiscoveryCapabilities capabilities)
    {
        if (capabilities.Live is { } live)
        {
            checks.Add(new HealthCheckItem(
                "Live queries",
                live.Protocol,
                live.Enabled ? "Operational" : "Disabled",
                live.Enabled ? DashboardTones.Ok : DashboardTones.Muted,
                null,
                string.Create(CultureInfo.InvariantCulture, $"{live.MaxQueriesPerStream} queries/stream · {live.MaxRowsPerQuery} rows/query")));
        }

        if (capabilities.Realtime is { } realtime)
        {
            checks.Add(new HealthCheckItem(
                "Realtime streams",
                string.IsNullOrWhiteSpace(realtime.Transport) ? null : realtime.Transport.Trim().ToUpperInvariant(),
                realtime.Enabled ? "Operational" : "Disabled",
                realtime.Enabled ? DashboardTones.Ok : DashboardTones.Muted,
                null,
                string.Create(CultureInfo.InvariantCulture, $"Up to {realtime.MaxPerProject} streams/project")));
        }

        if (capabilities.Backups is { } backups)
        {
            checks.Add(new HealthCheckItem(
                "Backups",
                backups.Storage,
                backups.Enabled ? "Operational" : "Disabled",
                backups.Enabled ? DashboardTones.Ok : DashboardTones.Muted,
                null,
                string.Create(CultureInfo.InvariantCulture, $"{(backups.Scheduled ? "Scheduled" : "On-demand")} · up to {DashboardFormat.Bytes(backups.MaxBytes)}")));
        }

        if (capabilities.Webhooks is { } webhooks)
        {
            checks.Add(new HealthCheckItem(
                "Webhooks",
                string.Create(CultureInfo.InvariantCulture, $"{webhooks.Events?.Count ?? 0} events"),
                webhooks.Enabled ? "Operational" : "Disabled",
                webhooks.Enabled ? DashboardTones.Ok : DashboardTones.Muted,
                null,
                string.Create(CultureInfo.InvariantCulture, $"Up to {webhooks.MaxPerProject}/project · {webhooks.MaxAttempts} attempts")));
        }

        if (capabilities.Analytics is { } analytics)
        {
            checks.Add(new HealthCheckItem(
                "Analytics",
                string.Create(CultureInfo.InvariantCulture, $"{analytics.FlushIntervalSeconds}s flush"),
                analytics.Enabled ? "Operational" : "Disabled",
                analytics.Enabled ? DashboardTones.Ok : DashboardTones.Muted,
                null,
                string.Create(CultureInfo.InvariantCulture, $"{analytics.MinuteRetentionHours}h minute · {analytics.HourRetentionDays}d hourly retention")));
        }

        if (capabilities.Tiering is { } tiering)
        {
            checks.Add(new HealthCheckItem(
                "Storage tiering",
                tiering.ColdStore,
                tiering.Enabled ? "Operational" : "Disabled",
                tiering.Enabled ? DashboardTones.Ok : DashboardTones.Muted,
                null,
                tiering.Enabled ? "Automatic cold-store offloading active." : "Cold-store tiering is disabled."));
        }

        if (capabilities.OAuth is { } oauth)
        {
            checks.Add(new HealthCheckItem(
                "OAuth & OIDC",
                oauth.SocialProviders is { Count: > 0 } providers ? string.Join(", ", providers) : "OIDC",
                oauth.Enabled ? "Operational" : "Disabled",
                oauth.Enabled ? DashboardTones.Ok : DashboardTones.Muted,
                null,
                oauth.Enabled ? "Identity provider endpoints active." : "OAuth endpoints disabled."));
        }

        checks.Add(new HealthCheckItem(
            "Email delivery",
            null,
            capabilities.Email ? "Operational" : "Disabled",
            capabilities.Email ? DashboardTones.Ok : DashboardTones.Muted,
            null,
            capabilities.Email ? "Transactional email delivery configured." : "Outbound email delivery not configured."));
    }

    private static List<HealthCheckItem> BuildRegionChecks(
        DiscoveryResponse? discovery,
        RegionMeta activeMeta)
    {
        if (discovery?.Regions is { Count: > 0 } peers)
        {
            var list = new List<HealthCheckItem>(peers.Count);
            foreach (var peer in peers)
            {
                if (peer is null)
                {
                    continue;
                }
                var meta = RegionCatalog.Resolve(peer.Region);
                var name = string.IsNullOrWhiteSpace(peer.Name)
                    || string.Equals(peer.Name.Trim(), peer.Region?.Trim(), StringComparison.OrdinalIgnoreCase)
                    ? meta.Name
                    : peer.Name.Trim();
                var code = string.IsNullOrWhiteSpace(peer.Region) ? meta.Code.ToUpperInvariant() : peer.Region.ToUpperInvariant();
                var isPrimary = string.Equals(peer.Region, activeMeta.Code, StringComparison.OrdinalIgnoreCase);
                var (label, tone) = MapRegionStatus(peer.Status);
                var host = FormatEndpointHost(peer.Url);
                var detail = isPrimary
                    ? (host.Length > 0 ? $"Active region · {host}" : $"Active region · {meta.Country}")
                    : (host.Length > 0 ? host : meta.Country);

                list.Add(new HealthCheckItem(name, code, label, tone, null, detail));
            }

            if (list.Count > 0)
            {
                return list;
            }
        }

        return
        [
            new HealthCheckItem(
                activeMeta.Name,
                activeMeta.Code.ToUpperInvariant(),
                "Unknown",
                DashboardTones.Muted,
                null,
                $"Active region · {activeMeta.Country}"),
        ];
    }

    private static (string Label, string Tone) MapRegionStatus(string? status) =>
        (status ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            RegionStatuses.Healthy => ("Healthy", DashboardTones.Ok),
            RegionStatuses.Pending => ("Pending", DashboardTones.Warn),
            RegionStatuses.Unreachable => ("Unreachable", DashboardTones.Danger),
            _ => ("Unknown", DashboardTones.Muted),
        };

    private static string FormatEndpointHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var host = Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            ? (parsed.IsLoopback ? string.Empty : parsed.Host)
            : url.Trim();
        if (host.Length == 0
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || System.Net.IPAddress.TryParse(host, out _))
        {
            return string.Empty;
        }

        return host;
    }
}
