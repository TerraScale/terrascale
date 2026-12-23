using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting;

public sealed record CertificateCheck(string Hostname, int Seconds)
{
    internal const int MaxSeconds = 60;
}

public sealed partial class CertificateChecks(
    PeerDiscovery discovery,
    ReplicationConfig replication,
    PeerHttpClient peers,
    TimeProvider timeProvider,
    ILogger<CertificateChecks> logger)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, long> blockedUntil = new(StringComparer.Ordinal);

    internal async ValueTask<bool> TryStartAsync(CertificateCheck check, CancellationToken cancellationToken)
    {
        if (Keeper() is not { } keeper)
        {
            return TryStart(check);
        }
        if (await peers.StartCertificateCheckAsync(keeper, check, cancellationToken) is { } started)
        {
            return started;
        }
        LogNoAnswer(logger, keeper.Node);
        return false;
    }

    internal bool TryStart(CertificateCheck check)
    {
        var now = timeProvider.GetTimestamp();
        lock (gate)
        {
            foreach (var (hostname, until) in blockedUntil)
            {
                if (until <= now)
                {
                    blockedUntil.Remove(hostname);
                }
            }
            return blockedUntil.TryAdd(check.Hostname, now + check.Seconds * timeProvider.TimestampFrequency);
        }
    }

    private PeerDescriptor? Keeper() => discovery.GetPeers()
        .Where(peer => string.CompareOrdinal(peer.Node, replication.NodeId) < 0 && discovery.IsReachable(peer.Node))
        .MinBy(static peer => peer.Node, StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Node {Node}, which spaces the certificate checks of all nodes, did not answer")]
    private static partial void LogNoAnswer(ILogger logger, string node);
}

public sealed class StartCertificateCheckEndpoint(PeerAuth auth, CertificateChecks checks) : Endpoint<CertificateCheck, IResult>
{
    internal const string Path = "internal/hosting/certificate-check";

    public override void Configure()
    {
        Post("/" + Path);
        AuthenticateInHandler();
        Tags("App domains");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<bool>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CertificateCheck request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(auth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => request is { Hostname.Length: > 0 and <= 253, Seconds: > 0 and <= CertificateCheck.MaxSeconds }
                ? Results.Ok(checks.TryStart(request))
                : Results.BadRequest(),
        });
}
