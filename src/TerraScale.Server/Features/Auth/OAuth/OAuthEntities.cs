using System.Collections.Immutable;
using System.Text.Json;

namespace TerraScale.Server.Features.Auth.OAuth;

public sealed record OAuthApplication(OAuthClientRecord Client)
{
    public string Id => Client.Info.Id;

    public string ClientId => Client.Info.ClientId;
}

public sealed class OAuthAuthorization
{
    public string? Id { get; set; }

    public string? ApplicationId { get; set; }

    public string? ClientId { get; set; }

    public string? Subject { get; set; }

    public string? Status { get; set; }

    public string? Type { get; set; }

    public ImmutableArray<string> Scopes { get; set; } = [];

    public DateTimeOffset? CreationDate { get; set; }

    public ImmutableDictionary<string, JsonElement> Properties { get; set; } = ImmutableDictionary.Create<string, JsonElement>(StringComparer.Ordinal);

    public long IssuedHlc { get; set; }

    public string? CredentialFingerprint { get; set; }

    public string? Version { get; set; }
}

public sealed class OAuthToken
{
    public string? Id { get; set; }

    public string? ApplicationId { get; set; }

    public string? AuthorizationId { get; set; }

    public string? Subject { get; set; }

    public string? Status { get; set; }

    public string? Type { get; set; }

    public DateTimeOffset? CreationDate { get; set; }

    public DateTimeOffset? ExpirationDate { get; set; }

    public DateTimeOffset? RedemptionDate { get; set; }

    public string? Payload { get; set; }

    public string? ReferenceId { get; set; }

    public ImmutableDictionary<string, JsonElement> Properties { get; set; } = ImmutableDictionary.Create<string, JsonElement>(StringComparer.Ordinal);

    public string? Version { get; set; }
}

public sealed record OAuthScope(string Name, string DisplayName, string Description);
