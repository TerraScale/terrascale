using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PeerAuthorized;

public readonly record struct PeerUnauthorized(string Reason);

public readonly union PeerAuthOutcome(PeerAuthorized, PeerUnauthorized);

public sealed class PeerAuth(ReplicationConfig config)
{
    public const string HeaderName = "X-TerraScale-Peer-Secret";

    public PeerAuthOutcome Verify(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var provided = context.Request.Headers[HeaderName].ToString();
        if (provided.Length == 0)
        {
            return new PeerUnauthorized("Missing peer secret.");
        }

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        return CryptographicOperations.FixedTimeEquals(providedHash, config.PeerSecretHash)
            ? new PeerAuthorized()
            : new PeerUnauthorized("Invalid peer secret.");
    }

    public static IResult UnauthorizedResult(PeerUnauthorized denied) =>
        Results.Json(
            new ReplicationError("unauthorized", denied.Reason),
            ReplicationJsonContext.Default.ReplicationError,
            statusCode: StatusCodes.Status401Unauthorized);

    public static IResult ErrorResult(int statusCode, string code, string message) =>
        Results.Json(new ReplicationError(code, message), ReplicationJsonContext.Default.ReplicationError, statusCode: statusCode);
}
