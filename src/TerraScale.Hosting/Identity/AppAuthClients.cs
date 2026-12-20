using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed record AppAuthClient(
    string Id,
    string Name,
    string Issuer,
    IReadOnlyList<string> RedirectUris,
    IReadOnlyList<string> Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? PreviousSecretExpiresAt,
    int RefreshTokenLifetimeSeconds,
    int RefreshTokenIdleSeconds,
    string? BackchannelLogoutUri = null);

public sealed record AppAuthClientSecret(AppAuthClient Client, string ClientSecret)
{
    public override string ToString() => nameof(AppAuthClientSecret);
}

public sealed record AppAuthClientList(IReadOnlyList<AppAuthClient> Items);
public sealed record CreateAppAuthClientRequest(
    string Name,
    IReadOnlyList<string> RedirectUris,
    IReadOnlyList<string>? Scopes = null,
    int? RefreshTokenLifetimeSeconds = null,
    int? RefreshTokenIdleSeconds = null,
    string? BackchannelLogoutUri = null);

public sealed record UpdateAppAuthClientRequest(
    string? Name = null,
    IReadOnlyList<string>? RedirectUris = null,
    IReadOnlyList<string>? Scopes = null,
    int? RefreshTokenLifetimeSeconds = null,
    int? RefreshTokenIdleSeconds = null,
    string? BackchannelLogoutUri = null);
public sealed record RotateAppAuthClientRequest(int? GraceSeconds = null);

public readonly union AppAuthClientResult(AppAuthClient, HostingError);
public readonly union AppAuthClientSecretResult(AppAuthClientSecret, HostingError);
public readonly union AppAuthClientListResult(AppAuthClientList, HostingError);

internal sealed record StoredAuthClient(
    AppAuthClient Client, string ProjectId, AuthClientSecret[] Secrets, DateTimeOffset UpdatedAt);

internal sealed record AuthClientSecret(string Digest, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt);

internal sealed record AuthClientData(
    string[] RedirectUris, string[] Scopes, AuthClientSecret[] Secrets, int? RefreshLifetime = null, int? RefreshIdle = null, string? BackchannelLogoutUri = null);

internal readonly union StoredAuthClientResult(StoredAuthClient, HostingError);

public sealed record AppAuthLimits(int MinRefreshLifetime = AppAuthClients.MinRefreshLifetime, int MinRefreshIdle = AppAuthClients.MinRefreshIdle);

public sealed class AppAuthClients(DocumentEngine engine, HostingDatabase database, AppOrigins origins, AppAuthLimits limits, TimeProvider time)
{
    public const int MaxClients = 20;
    public const int MaxRedirectUris = 10;
    public const int MaxGraceSeconds = 7 * 24 * 3600;
    public const string OfflineScope = "offline_access";
    public const int DefaultRefreshLifetime = 30 * 24 * 3600;
    public const int DefaultRefreshIdle = 7 * 24 * 3600;
    public const int MinRefreshLifetime = 3600;
    public const int MaxRefreshLifetime = 365 * 24 * 3600;
    public const int MinRefreshIdle = 300;
    public static readonly IReadOnlyList<string> SupportedScopes = ["openid", "profile", "email", OfflineScope];
    public static readonly IReadOnlyList<string> DefaultScopes = ["openid", "profile", "email"];
    private static readonly HostingError MissingClient = new(404, "auth_client_not_found", "The sign-in client was not found.");

    public string Issuer(AppKey key) => origins.Url(key) + "/_auth";

    public bool IsCanonical(AppKey key, string host) => origins.Resolve(host) == key;

    public async ValueTask<AppAuthClientListResult> ListAsync(AppKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        var query = new QueryRequest(Where: Eq("app_id", key.Id), Sort: [new SortSpec("name")], Limit: MaxClients, IncludeTotal: false);
        return await engine.QueryAsync(database.DatabaseKey, HostingSchema.AuthClients, query, ct) switch
        {
            QueryResponse page => ReadList(key, page),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppAuthClientResult> GetAsync(AppKey key, string clientId, CancellationToken ct) =>
        await LoadAsync(key, clientId, ct) switch
        {
            StoredAuthClient stored => stored.Client,
            HostingError error => error,
        };

    public async ValueTask<AppAuthClientSecretResult> CreateAsync(AppKey key, CreateAppAuthClientRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        var lifetime = request.RefreshTokenLifetimeSeconds ?? DefaultRefreshLifetime;
        var idle = request.RefreshTokenIdleSeconds ?? Math.Min(DefaultRefreshIdle, lifetime);
        var logout = request.BackchannelLogoutUri is { Length: > 0 } uri ? uri : null;
        if ((Validate(request.Name, request.RedirectUris, request.Scopes ?? DefaultScopes) ?? ValidateRefresh(lifetime, idle) ?? ValidateLogout(logout)) is { } invalid)
        {
            return invalid;
        }

        var existing = await ListAsync(key, ct);
        if (existing is HostingError failure)
        {
            return failure;
        }

        if (existing is AppAuthClientList { Items.Count: >= MaxClients })
        {
            return new HostingError(409, "auth_client_limit", $"An app can register up to {MaxClients} sign-in clients.");
        }

        var now = time.GetUtcNow();
        var id = "tsc_" + RandomNumberGenerator.GetHexString(24, lowercase: true);
        var secret = NewSecret(out var digest);
        var data = new AuthClientData([.. request.RedirectUris], [.. Scopes(request.Scopes ?? DefaultScopes)], [new AuthClientSecret(digest, now, null)], lifetime, idle, logout);
        var payload = JsonSerializer.SerializeToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["project_id"] = key.ProjectId,
            ["app_id"] = key.Id,
            ["name"] = request.Name.Trim(),
            ["client"] = data,
        }, HostingJson.Options);
        return await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.AuthClients, payload, id, ct) switch
        {
            StoredDocument document => Read(key, document) switch
            {
                StoredAuthClient stored => new AppAuthClientSecret(stored.Client, secret),
                HostingError error => error,
            },
            ForeignKeyFailure => HostingError.Missing(),
            UniqueConstraintFailure => HostingError.Conflict(),
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppAuthClientResult> UpdateAsync(AppKey key, string clientId, UpdateAppAuthClientRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var loaded = await LoadAsync(key, clientId, ct);
        if (loaded is not StoredAuthClient stored)
        {
            return loaded switch
            {
                HostingError error => error,
                StoredAuthClient => HostingError.Storage(),
            };
        }

        var name = request.Name ?? stored.Client.Name;
        var redirects = request.RedirectUris ?? stored.Client.RedirectUris;
        var scopes = request.Scopes ?? stored.Client.Scopes;
        var lifetime = request.RefreshTokenLifetimeSeconds ?? stored.Client.RefreshTokenLifetimeSeconds;
        var idle = request.RefreshTokenIdleSeconds ?? Math.Min(stored.Client.RefreshTokenIdleSeconds, lifetime);
        var logout = request.BackchannelLogoutUri switch
        {
            null => stored.Client.BackchannelLogoutUri,
            { Length: 0 } => null,
            var uri => uri,
        };
        if ((Validate(name, redirects, scopes) ?? ValidateRefresh(lifetime, idle) ?? ValidateLogout(logout)) is { } invalid)
        {
            return invalid;
        }

        var data = new AuthClientData([.. redirects], [.. Scopes(scopes)], stored.Secrets, lifetime, idle, logout);
        return await SaveAsync(key, stored, name.Trim(), data, ct) switch
        {
            StoredAuthClient saved => saved.Client,
            HostingError error => error,
        };
    }

    public async ValueTask<AppAuthClientSecretResult> RotateAsync(AppKey key, string clientId, RotateAppAuthClientRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.GraceSeconds is < 0 or > MaxGraceSeconds)
        {
            return HostingError.Invalid($"Keep the previous secret for 0 to {MaxGraceSeconds} seconds.");
        }

        var loaded = await LoadAsync(key, clientId, ct);
        if (loaded is not StoredAuthClient stored)
        {
            return loaded switch
            {
                HostingError error => error,
                StoredAuthClient => HostingError.Storage(),
            };
        }

        var now = time.GetUtcNow();
        var secret = NewSecret(out var digest);
        AuthClientSecret[] secrets = request.GraceSeconds is > 0 and var grace && Current(stored.Secrets, now) is { } previous
            ? [new AuthClientSecret(digest, now, null), previous with { ExpiresAt = now.AddSeconds(grace) }]
            : [new AuthClientSecret(digest, now, null)];
        var data = new AuthClientData([.. stored.Client.RedirectUris], [.. stored.Client.Scopes], secrets,
            stored.Client.RefreshTokenLifetimeSeconds, stored.Client.RefreshTokenIdleSeconds, stored.Client.BackchannelLogoutUri);
        return await SaveAsync(key, stored, stored.Client.Name, data, ct) switch
        {
            StoredAuthClient saved => new AppAuthClientSecret(saved.Client, secret),
            HostingError error => error,
        };
    }

    public async ValueTask<HostingResult> DeleteAsync(AppKey key, string clientId, CancellationToken ct) =>
        await LoadAsync(key, clientId, ct) switch
        {
            StoredAuthClient stored => await engine.DeleteDocumentConditionalAsync(
                database.DatabaseKey,
                HostingSchema.AuthClients,
                stored.Client.Id,
                stored.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                ct) switch
            {
                DocumentDeleted => new HostingSuccess(),
                DocumentNotFound or PreconditionFailed => HostingError.Conflict(),
                CollectionNotFound or EngineValidationFailure or ForeignKeyFailure or StorageFailure => HostingError.Storage(),
            },
            HostingError error => error,
        };

    internal async ValueTask<StoredAuthClientResult> AuthenticateAsync(AppKey key, string clientId, string secret, CancellationToken ct)
    {
        var loaded = await LoadAsync(key, clientId, ct);
        if (loaded is not StoredAuthClient stored)
        {
            return loaded;
        }

        var now = time.GetUtcNow();
        var presented = Digest(secret);
        var matched = false;
        foreach (var item in stored.Secrets)
        {
            var live = item.ExpiresAt is not { } expires || expires > now;
            matched |= CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(item.Digest), Encoding.ASCII.GetBytes(presented)) && live;
        }

        return matched && secret.Length is > 0 and <= 256 ? stored : MissingClient;
    }

    internal async ValueTask<StoredAuthClientResult> LoadAsync(AppKey key, string clientId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (clientId is not { Length: 28 } || !clientId.StartsWith("tsc_", StringComparison.Ordinal) || !Identifiers.IsValidDocumentId(clientId))
        {
            return MissingClient;
        }

        return await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.AuthClients, clientId, cancellationToken: ct) switch
        {
            StoredDocument document => Read(key, document),
            DocumentNotFound => MissingClient,
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    internal static bool IsLoopback(Uri uri) =>
        uri.Host is "localhost" || IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);

    private async ValueTask<StoredAuthClientResult> SaveAsync(AppKey key, StoredAuthClient stored, string name, AuthClientData data, CancellationToken ct)
    {
        var patch = JsonSerializer.SerializeToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["name"] = name,
            ["client"] = data,
        }, HostingJson.Options);
        return await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            HostingSchema.AuthClients,
            stored.Client.Id,
            patch,
            partial: true,
            stored.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
            ct) switch
        {
            StoredDocument document => Read(key, document),
            PreconditionFailed or DocumentNotFound => HostingError.Conflict(),
            ForeignKeyFailure or UniqueConstraintFailure or CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private AppAuthClientListResult ReadList(AppKey key, QueryResponse page)
    {
        var items = new List<AppAuthClient>(page.Items.Count);
        foreach (var document in page.Items)
        {
            if (Read(key, document) is not StoredAuthClient stored)
            {
                return HostingError.Storage();
            }

            items.Add(stored.Client);
        }

        return new AppAuthClientList(items);
    }

    private StoredAuthClientResult Read(AppKey key, StoredDocument document)
    {
        var data = document.Data;
        if (!Matches(data, "project_id", key.ProjectId) || !Matches(data, "app_id", key.Id))
        {
            return MissingClient;
        }

        try
        {
            if (!data.TryGetValue("name", out var name) || name.GetString() is not { Length: > 0 } label
                || !data.TryGetValue("client", out var json) || json.Deserialize<AuthClientData>(HostingJson.Options) is not { } client
                || client.RedirectUris is not { Length: > 0 } || client.Scopes is not { Length: > 0 } || client.Secrets is not { Length: > 0 })
            {
                return HostingError.Storage();
            }

            var now = time.GetUtcNow();
            var previous = client.Secrets.Where(item => item.ExpiresAt is { } expires && expires > now).Select(item => item.ExpiresAt).Max();
            var lifetime = client.RefreshLifetime ?? DefaultRefreshLifetime;
            var info = new AppAuthClient(document.Id, label, Issuer(key), client.RedirectUris, client.Scopes, document.CreatedAt, document.UpdatedAt, previous,
                lifetime, client.RefreshIdle ?? Math.Min(DefaultRefreshIdle, lifetime), client.BackchannelLogoutUri);
            return new StoredAuthClient(info, key.ProjectId, client.Secrets, document.UpdatedAt);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return HostingError.Storage();
        }
    }

    private static AuthClientSecret? Current(AuthClientSecret[] secrets, DateTimeOffset now) =>
        secrets.FirstOrDefault(item => item.ExpiresAt is null) ?? secrets.FirstOrDefault(item => item.ExpiresAt > now);

    private static bool Matches(IReadOnlyDictionary<string, JsonElement> data, string field, string expected) =>
        data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, HostingJson.Options));

    private static string NewSecret(out string digest)
    {
        var secret = "tss_" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        digest = Digest(secret);
        return secret;
    }

    private static string Digest(string secret) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static IEnumerable<string> Scopes(IReadOnlyList<string> scopes) =>
        SupportedScopes.Where(scope => scopes.Contains(scope, StringComparer.Ordinal));

    private static HostingError? Validate(string? name, IReadOnlyList<string>? redirects, IReadOnlyList<string>? scopes)
    {
        if (name?.Trim() is not { Length: >= 1 and <= 80 } trimmed || trimmed.Any(char.IsControl))
        {
            return HostingError.Invalid("Name the client with 1 to 80 characters.");
        }

        if (redirects is not { Count: >= 1 and <= MaxRedirectUris } || redirects.Distinct(StringComparer.Ordinal).Count() != redirects.Count
            || !redirects.All(ValidRedirect))
        {
            return HostingError.Invalid(
                $"Register 1 to {MaxRedirectUris} distinct absolute redirect URIs without fragments. Use https, or http only on a loopback host for development.");
        }

        if (scopes is not { Count: >= 1 } || !scopes.Contains("openid", StringComparer.Ordinal)
            || !scopes.All(scope => SupportedScopes.Contains(scope, StringComparer.Ordinal)))
        {
            return HostingError.Invalid("Allow openid plus any of profile, email and offline_access.");
        }

        return null;
    }

    private static HostingError? ValidateLogout(string? uri) =>
        uri is null || ValidRedirect(uri)
            ? null
            : HostingError.Invalid("Use an absolute backchannelLogoutUri without a fragment. Use https, or http only on a loopback host for development.");

    private HostingError? ValidateRefresh(int lifetime, int idle) =>
        lifetime < limits.MinRefreshLifetime || lifetime > MaxRefreshLifetime
            ? HostingError.Invalid($"Set refreshTokenLifetimeSeconds from {limits.MinRefreshLifetime} to {MaxRefreshLifetime}.")
            : idle < limits.MinRefreshIdle || idle > lifetime
                ? HostingError.Invalid($"Set refreshTokenIdleSeconds from {limits.MinRefreshIdle} up to the refresh token lifetime.")
                : null;

    private static bool ValidRedirect(string? value)
    {
        if (value is not { Length: >= 10 and <= 512 } || value.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c))
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Fragment.Length != 0 || value.Contains('#')
            || uri.UserInfo.Length != 0 || uri.Host.Length == 0)
        {
            return false;
        }

        return uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && IsLoopback(uri);
    }
}
