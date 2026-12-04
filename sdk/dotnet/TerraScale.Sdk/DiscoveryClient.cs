namespace TerraScale.Sdk;

public sealed class DiscoveryClient
{
    private readonly SdkTransport _transport;

    internal DiscoveryClient(SdkTransport transport) => _transport = transport;

    public Task<GetHealthOutcome> GetHealthAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HealthResponse, GetHealthOutcome>("health", static body => body, cancellationToken);

    public Task<GetReadinessOutcome> GetReadinessAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<HealthResponse, GetReadinessOutcome>("ready", static body => body, cancellationToken);

    public Task<GetDiscoveryOutcome> GetDiscoveryAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<DiscoveryResponse, GetDiscoveryOutcome>("discovery", static body => body, cancellationToken);

    public Task<ListRegionsOutcome> ListRegionsAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<IReadOnlyList<RegionPeer>, ListRegionsOutcome>("regions", static body => body, cancellationToken);

    public Task<GetOpenIdConfigurationOutcome> GetOpenIdConfigurationAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<OpenIdConfiguration, GetOpenIdConfigurationOutcome>(
            ".well-known/openid-configuration",
            static body => body,
            cancellationToken);

    public Task<GetJwksOutcome> GetJwksAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<JsonWebKeySet, GetJwksOutcome>(".well-known/jwks.json", static body => body, cancellationToken);
}
