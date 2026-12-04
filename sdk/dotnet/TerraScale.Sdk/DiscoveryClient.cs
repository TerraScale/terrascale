namespace TerraScale.Sdk;

public readonly union GetHealthOutcome(
    HealthResponse,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<GetHealthOutcome>
{
    static GetHealthOutcome ISdkOutcome<GetHealthOutcome>.FromError(SdkErrorReply error) => error.Unexpected();

    static GetHealthOutcome ISdkOutcome<GetHealthOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static GetHealthOutcome ISdkOutcome<GetHealthOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static GetHealthOutcome ISdkOutcome<GetHealthOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static GetHealthOutcome ISdkOutcome<GetHealthOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union GetReadinessOutcome(
    HealthResponse,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<GetReadinessOutcome>
{
    static GetReadinessOutcome ISdkOutcome<GetReadinessOutcome>.FromError(SdkErrorReply error) => error.Unexpected();

    static GetReadinessOutcome ISdkOutcome<GetReadinessOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static GetReadinessOutcome ISdkOutcome<GetReadinessOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static GetReadinessOutcome ISdkOutcome<GetReadinessOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static GetReadinessOutcome ISdkOutcome<GetReadinessOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union GetDiscoveryOutcome(
    DiscoveryResponse,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<GetDiscoveryOutcome>
{
    static GetDiscoveryOutcome ISdkOutcome<GetDiscoveryOutcome>.FromError(SdkErrorReply error) => error.Unexpected();

    static GetDiscoveryOutcome ISdkOutcome<GetDiscoveryOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static GetDiscoveryOutcome ISdkOutcome<GetDiscoveryOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static GetDiscoveryOutcome ISdkOutcome<GetDiscoveryOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static GetDiscoveryOutcome ISdkOutcome<GetDiscoveryOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union ListRegionsOutcome(
    IReadOnlyList<RegionPeer>,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<ListRegionsOutcome>
{
    static ListRegionsOutcome ISdkOutcome<ListRegionsOutcome>.FromError(SdkErrorReply error) => error.Unexpected();

    static ListRegionsOutcome ISdkOutcome<ListRegionsOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static ListRegionsOutcome ISdkOutcome<ListRegionsOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static ListRegionsOutcome ISdkOutcome<ListRegionsOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static ListRegionsOutcome ISdkOutcome<ListRegionsOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public sealed class DiscoveryClient
{
    private readonly SdkTransport _transport;

    internal DiscoveryClient(SdkTransport transport) => _transport = transport;

    public Task<GetHealthOutcome> GetHealthAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<HealthResponse, GetHealthOutcome>(
            HttpMethod.Get,
            "health",
            null,
            SdkJsonContext.Default.HealthResponse,
            static body => body,
            cancellationToken);

    public Task<GetReadinessOutcome> GetReadinessAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<HealthResponse, GetReadinessOutcome>(
            HttpMethod.Get,
            "ready",
            null,
            SdkJsonContext.Default.HealthResponse,
            static body => body,
            cancellationToken);

    public Task<GetDiscoveryOutcome> GetDiscoveryAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<DiscoveryResponse, GetDiscoveryOutcome>(
            HttpMethod.Get,
            "discovery",
            null,
            SdkJsonContext.Default.DiscoveryResponse,
            static body => body,
            cancellationToken);

    public Task<ListRegionsOutcome> ListRegionsAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<IReadOnlyList<RegionPeer>, ListRegionsOutcome>(
            HttpMethod.Get,
            "regions",
            null,
            SdkJsonContext.Default.IReadOnlyListRegionPeer,
            static body => body,
            cancellationToken);
}
