using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace TerraScale.Server.Features.Auth.OAuth;

public sealed class OAuthIssuerNode(
    ReplicationCoordinator coordinator,
    ReplicationConfig replication,
    CryptoService crypto,
    ServerConfig config,
    TimeProvider timeProvider)
{
    public const string Claim = "ts_node";

    private const int SecretSize = 32;
    private const int StampSize = sizeof(long);
    private const int PrefixSize = SecretSize + StampSize;
    private const int MaxCodeLength = 512;

    public string NodeId => replication.NodeId;

    public string CreateCode()
    {
        var body = new byte[PrefixSize + Encoding.UTF8.GetByteCount(NodeId)];
        RandomNumberGenerator.Fill(body.AsSpan(0, SecretSize));
        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(SecretSize, StampSize), timeProvider.GetUtcNow().ToUnixTimeSeconds());
        Encoding.UTF8.GetBytes(NodeId, body.AsSpan(PrefixSize));
        return CryptoService.Base64UrlEncode([.. body, .. crypto.SignOAuthCode(body)]);
    }

    public string? ReadCodeIssuer(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.Length > MaxCodeLength
            || !CryptoService.TryBase64UrlDecode(code, out var bytes)
            || bytes.Length <= PrefixSize + HMACSHA256.HashSizeInBytes)
        {
            return null;
        }

        var body = bytes.AsSpan(0, bytes.Length - HMACSHA256.HashSizeInBytes);
        return CryptographicOperations.FixedTimeEquals(crypto.SignOAuthCode(body), bytes.AsSpan(body.Length))
            && IsRecent(DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(body.Slice(SecretSize, StampSize))))
                ? Encoding.UTF8.GetString(body[PrefixSize..])
                : null;
    }

    public bool IsRecent(DateTimeOffset issuedAt) => timeProvider.GetUtcNow() - issuedAt <= config.Oidc.AuthCodeLifetime;

    public async ValueTask<bool> CatchUpAsync(string node, CancellationToken cancellationToken) =>
        !string.Equals(node, NodeId, StringComparison.Ordinal)
        && await coordinator.PullPlatformStoreFromPeerAsync(node, PlatformStorage.AuthDb, replication.BookmarkWaitTimeout, cancellationToken);
}

public sealed class FetchCodeFromIssuer(IOpenIddictTokenManager tokens, OAuthIssuerNode issuer) : IOpenIddictServerHandler<ValidateTokenContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateTokenContext>()
            .UseScopedHandler<FetchCodeFromIssuer>()
            .SetOrder(OpenIddictServerHandlers.Protection.ValidateReferenceTokenIdentifier.Descriptor.Order - 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(ValidateTokenContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.ValidTokenTypes.SetEquals([TokenTypeIdentifiers.Private.AuthorizationCode])
            || issuer.ReadCodeIssuer(context.Token) is not { } node
            || string.Equals(node, issuer.NodeId, StringComparison.Ordinal)
            || await tokens.FindByReferenceIdAsync(context.Token, context.CancellationToken) is not null
            || await issuer.CatchUpAsync(node, context.CancellationToken)
            || await tokens.FindByReferenceIdAsync(context.Token, context.CancellationToken) is not null)
        {
            return;
        }

        context.Reject(OpenIddictConstants.Errors.TemporarilyUnavailable, "The authorization code could not be checked with the server that issued it. Try again.");
    }
}

public sealed class FetchRefreshTokenFromIssuer(IOpenIddictTokenManager tokens, OAuthIssuerNode issuer) : IOpenIddictServerHandler<ValidateTokenContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateTokenContext>()
            .UseScopedHandler<FetchRefreshTokenFromIssuer>()
            .SetOrder(OpenIddictServerHandlers.Protection.RestoreTokenEntryProperties.Descriptor.Order - 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(ValidateTokenContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Principal is not { } principal
            || !principal.HasTokenType(TokenTypeIdentifiers.RefreshToken)
            || principal.GetTokenId() is not { Length: > 0 } id
            || principal.GetClaim(OAuthIssuerNode.Claim) is not { Length: > 0 } node
            || string.Equals(node, issuer.NodeId, StringComparison.Ordinal)
            || principal.GetCreationDate() is not { } issuedAt
            || !issuer.IsRecent(issuedAt)
            || await tokens.FindByIdAsync(id, context.CancellationToken) is not null
            || await issuer.CatchUpAsync(node, context.CancellationToken)
            || await tokens.FindByIdAsync(id, context.CancellationToken) is not null)
        {
            return;
        }

        context.Reject(OpenIddictConstants.Errors.TemporarilyUnavailable, "The refresh token could not be checked with the server that issued it. Try again.");
    }
}
