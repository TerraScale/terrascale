using System.Security.Cryptography;
using System.Text;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PeerAuthorized;

public readonly record struct PeerUnauthorized(string Reason);

public readonly record struct PeerRefused(string Node);

public readonly union PeerAuthOutcome(PeerAuthorized, PeerUnauthorized, PeerRefused);

public sealed class PeerAuth(ReplicationConfig config, ReplicationCoordinator coordinator)
{
    public const string HeaderName = "X-TerraScale-Peer-Secret";
    public const string NodeHeaderName = "X-TerraScale-Peer-Node";
    public const string NotAPeerCode = "not_a_peer";

    public PeerAuthOutcome Verify(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var provided = context.Request.Headers[HeaderName].ToString();
        if (provided.Length == 0)
        {
            return new PeerUnauthorized("Missing peer secret.");
        }

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        if (!CryptographicOperations.FixedTimeEquals(providedHash, config.PeerSecretHash))
        {
            return new PeerUnauthorized("Invalid peer secret.");
        }

        var node = context.Request.Headers[NodeHeaderName].ToString();
        return node.Length > 0 && coordinator.IsFormerPeer(node)
            ? new PeerRefused(node)
            : new PeerAuthorized();
    }

    public static IResult RefusedResult(PeerRefused refused) =>
        Results.Json(
            new ReplicationError(NotAPeerCode, $"This node no longer lists {refused.Node} as a peer."),
            ServerJson.Options,
            statusCode: StatusCodes.Status403Forbidden);

    public static IResult UnauthorizedResult(PeerUnauthorized denied) =>
        Results.Json(
            new ReplicationError("unauthorized", denied.Reason),
            ServerJson.Options,
            statusCode: StatusCodes.Status401Unauthorized);

    public static IResult ErrorResult(int statusCode, string code, string message) =>
        Results.Json(new ReplicationError(code, message), ServerJson.Options, statusCode: statusCode);
}
