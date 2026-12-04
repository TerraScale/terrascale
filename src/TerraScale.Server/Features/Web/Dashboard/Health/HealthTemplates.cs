using System.Globalization;
using System.Text;
using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web.Dashboard.Health;

public sealed record PlatformEndpoint(string Path, string Name, string Description);

public sealed record HealthProbe(bool Healthy, TimeSpan Latency, string Detail);

public static class HealthTemplates
{
    public const string ViewSignals = "{\"activeTab\":\"health\"}";

    public static IReadOnlyList<PlatformEndpoint> Endpoints { get; } =
    [
        new("/health", "Liveness", "Process is up and serving requests."),
        new("/ready", "Readiness", "Node is ready to accept traffic."),
        new("/discovery", "Discovery", "Service metadata, peers, and endpoint directory."),
        new("/regions", "Regions", "Configured regions and peer nodes."),
        new("/docs", "OpenAPI", "Machine-readable API specification."),
    ];

    public static string RenderWorkspace(HealthProbe probe, ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(config);
        var latency = probe.Latency.TotalMilliseconds.ToString("0.00", CultureInfo.InvariantCulture);
        var banner = probe.Healthy
            ? $"<div class=\"alert alert-ok\"><span><strong>Healthy</strong> · System store round-trip {latency} ms · {WebHtml.Enc(probe.Detail)}</span></div>"
            : $"<div class=\"alert alert-error\"><span><strong>Degraded</strong> · System store round-trip {latency} ms · {WebHtml.Enc(probe.Detail)}</span></div>";
        var statusBadge = probe.Healthy
            ? "<span class=\"badge badge-ok\">Healthy</span>"
            : "<span class=\"badge badge-danger\">Degraded</span>";
        return $"""
            <main id="workspace-main" class="workspace">
            <header class="workspace-header">
            <div class="stack-sm"><h1 class="workspace-title">Discovery &amp; Health</h1><span class="muted">Live node status, configured regions, and platform service endpoints.</span></div>
            <button type="button" class="btn btn-secondary btn-sm" data-on:click="@get('/app/_/health')">Refresh</button>
            </header>
            <div class="workspace-body stack-lg">
            {banner}
            <section class="grid-4">
            <div class="stat-card"><span class="stat-label">Status</span><span class="stat-value">{statusBadge}</span><span class="stat-sub">Measured on every refresh</span></div>
            <div class="stat-card"><span class="stat-label">Latency</span><span class="stat-value">{latency} ms</span><span class="stat-sub">System store round-trip</span></div>
            <div class="stat-card"><span class="stat-label">Region</span><span class="stat-value mono">{WebHtml.Enc(config.Region)}</span><span class="stat-sub">{AppShellTemplate.Count(config.Regions.Count)} configured</span></div>
            <div class="stat-card"><span class="stat-label">Node</span><span class="stat-value mono truncate">{WebHtml.Enc(config.Node)}</span><span class="stat-sub mono truncate">{WebHtml.Enc(config.PublicUrl)}</span></div>
            </section>
            {RenderRegions(config)}
            {RenderEndpoints(config)}
            </div>
            </main>
            """;
    }

    private static string RenderRegions(ServerConfig config)
    {
        var rows = new StringBuilder();
        for (var i = 0; i < config.Regions.Count; i++)
        {
            var peer = config.Regions[i];
            var statusClass = peer.Status == "healthy" ? "badge-ok" : "badge-warn";
            var localBadge = peer.Region == config.Region ? " <span class=\"badge badge-accent\">This node</span>" : string.Empty;
            rows.Append(CultureInfo.InvariantCulture, $"""
                <tr>
                <td class="mono">{WebHtml.Enc(peer.Region)}{localBadge}</td>
                <td>{WebHtml.Enc(peer.Name)}</td>
                <td class="mono"><a href="{WebHtml.Enc(peer.Url)}" target="_blank" rel="noopener noreferrer">{WebHtml.Enc(peer.Url)}</a></td>
                <td><span class="badge {statusClass}">{WebHtml.Enc(peer.Status)}</span></td>
                </tr>
                """);
        }

        return $"""
            <section class="card stack">
            <div class="card-header"><div><h2 class="card-title">Regions &amp; peers</h2><p class="card-sub">Peers are configured with TS_PEERS on each node.</p></div></div>
            <div class="table-wrap">
            <table class="table">
            <thead><tr><th>Region</th><th>Name</th><th>URL</th><th>Status</th></tr></thead>
            <tbody>
            {rows}
            </tbody>
            </table>
            </div>
            </section>
            """;
    }

    private static string RenderEndpoints(ServerConfig config)
    {
        var rows = new StringBuilder();
        for (var i = 0; i < Endpoints.Count; i++)
        {
            var endpoint = Endpoints[i];
            rows.Append(CultureInfo.InvariantCulture, $"""
                <tr>
                <td>{WebHtml.Enc(endpoint.Name)}</td>
                <td class="mono"><a href="{WebHtml.Enc(endpoint.Path)}" target="_blank" rel="noopener noreferrer">{WebHtml.Enc(config.PublicUrl + endpoint.Path)}</a></td>
                <td class="muted">{WebHtml.Enc(endpoint.Description)}</td>
                </tr>
                """);
        }

        return $"""
            <section class="card stack">
            <div class="card-header"><div><h2 class="card-title">Platform service endpoints</h2><p class="card-sub">Public, unauthenticated endpoints for load balancers, SDKs, and tooling.</p></div></div>
            <div class="table-wrap">
            <table class="table">
            <thead><tr><th>Service</th><th>Endpoint</th><th>Purpose</th></tr></thead>
            <tbody>
            {rows}
            </tbody>
            </table>
            </div>
            </section>
            """;
    }
}
