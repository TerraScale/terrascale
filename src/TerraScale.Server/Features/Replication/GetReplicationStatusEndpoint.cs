using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public static class ReplicationStatusSync
{
    public const string HintHeader = "X-TerraScale-Sync-Hint";

    public const string ClockHeader = "X-TerraScale-Clock-Ms";

    public static string Digest(ReplicationStatusResponse status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var view = new SyncView(
            status.Node,
            status.Region,
            status.Databases,
            status.Index,
            status.Restores,
            status.Capabilities,
            status.PlatformLayout,
            status.Files,
            status.Retiring,
            status.HandedOver);
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(view, ServerJson.Options));
        return $"\"{Convert.ToHexStringLower(hash.AsSpan(0, 16))}\"";
    }

    public static long? ReadClock(string? raw) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixMs) && unixMs > 0 ? unixMs : null;

    private sealed record SyncView(
        string Node,
        string Region,
        IReadOnlyList<TerraScale.Engine.Replication.DatabaseReplicationSummary> Databases,
        ChangeIndexMark? Index,
        IReadOnlyList<RestoreEpochStatus>? Restores,
        ReplicationWireCapabilities? Capabilities,
        string? PlatformLayout,
        ReplicationFileHead? Files,
        bool Retiring,
        bool HandedOver);
}

public sealed class GetReplicationStatusEndpoint(
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    ReplicationWireMetrics metrics,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/replication/status");
        AuthenticateInHandler();
        Tags("Replication");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<ReplicationStatusResponse>(StatusCodes.Status200OK);
        Produces(StatusCodes.Status304NotModified);
        Produces<ReplicationError>(StatusCodes.Status401Unauthorized);
        Produces<ReplicationError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var auth = peerAuth.Verify(HttpContext);
        return auth switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await StatusAsync(cancellationToken),
        };
    }

    private async ValueTask<IResult> StatusAsync(CancellationToken cancellationToken)
    {
        var request = HttpContext.Request.Headers;
        if (request.ContainsKey(ReplicationStatusSync.HintHeader))
        {
            coordinator.NoteSyncHint();
        }

        var peerRegion = coordinator.ResolvePeerRegion(request[PeerAuth.NodeHeaderName].ToString());
        var status = await coordinator.GetStatusAsync(cancellationToken, peerRegion);
        var digest = ReplicationStatusSync.Digest(status);
        var response = HttpContext.Response.Headers;
        response.ETag = digest;
        response[ReplicationStatusSync.ClockHeader] = timeProvider.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        if (string.Equals(request.IfNoneMatch.ToString(), digest, StringComparison.Ordinal))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return ReplicationPayloadResult.Create(
            HttpContext,
            status with { Compression = metrics.Summarize() },
            ReplicationWireKind.Control,
            metrics);
    }
}
