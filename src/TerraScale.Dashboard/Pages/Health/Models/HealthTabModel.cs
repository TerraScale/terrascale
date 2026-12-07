using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Health.Models;

public sealed record DiscoveryLink(string Name, string Path, string? Advertised, string Description);

public sealed record CapabilityRow(string Name, bool? Enabled, string Detail);

public sealed record HealthTabModel(
    DashboardOptions Options,
    HealthResponse? Health,
    DashboardError? HealthError,
    HealthResponse? Readiness,
    DashboardError? ReadinessError,
    DiscoveryResponse? Discovery,
    DashboardError? DiscoveryError,
    IReadOnlyList<RegionPeer> Regions,
    DashboardError? RegionsError,
    string LiveLabel)
{
    public string Node => Health?.Node ?? Discovery?.Node ?? Options.Node;

    public string Region => Health?.Region ?? Discovery?.Region ?? Options.Region;

    public int HealthyRegions => Regions.Count(static peer => peer.IsHealthy);

    public bool IsThisNode(RegionPeer peer) =>
        peer is not null && (string.Equals(peer.Name, Options.Node, StringComparison.Ordinal) || string.Equals(peer.Name, Health?.Node, StringComparison.Ordinal));

    public IReadOnlyList<CapabilityRow> Capabilities =>
        Discovery?.Capabilities is { } capabilities ? HealthRoutes.CapabilityRows(capabilities) : [];

    public IReadOnlyList<DiscoveryLink> Links =>
    [
        new("OpenAPI reference", DashboardUrls.ApiDocs, Discovery?.Endpoints.Docs, "Interactive Scalar reference for every REST endpoint."),
        new("OpenAPI document", "/openapi/terrascale.json", Discovery?.Endpoints.OpenApi, "Machine-readable OpenAPI description."),
        new("OpenID configuration", "/.well-known/openid-configuration", Discovery?.Endpoints.OpenidConfiguration, "OIDC discovery for Sign in with TerraScale."),
        new("JSON Web Key Set", "/.well-known/jwks.json", Discovery?.Endpoints.Jwks, "Public keys that verify TerraScale ID tokens."),
        new("Health", "/health", null, "Liveness of this node."),
        new("Readiness", "/ready", null, "Readiness of this node to serve traffic."),
        new("Discovery", "/discovery", Discovery?.Endpoints.Discovery, "Region, node and endpoint discovery document."),
        new("Regions", "/regions", Discovery?.Endpoints.Regions, "Peer regions with live replication sync state."),
    ];
}
