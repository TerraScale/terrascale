using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server;

public sealed record RegionPeer(
    string Region,
    string Name,
    string Url,
    string Status)
{
    public ReplicationLag? Replication { get; init; }
}

public sealed record ReplicationLag(double P50Ms, double P95Ms, double LastMs, int Samples, int WindowSeconds);

public sealed record OidcConfig(
    string Issuer,
    TimeSpan AccessTokenLifetime,
    TimeSpan RefreshTokenLifetime,
    TimeSpan AuthCodeLifetime);

public sealed record SocialProviderConfig(string ClientId, string ClientSecret)
{
    public bool IsConfigured => ClientId.Length > 0 && ClientSecret.Length > 0;

    public bool IsPartial => (ClientId.Length > 0) != (ClientSecret.Length > 0);
}

public sealed record StripeConfig(string SecretKey, string WebhookSecret, string ProPriceId, string ScalePriceId)
{
    public const string PriceIdPrefix = "price_";

    public const string DefaultApiBase = "https://api.stripe.com";

    public string ApiBase { get; init; } = DefaultApiBase;

    public bool HasSecretKey => SecretKey.Length > 0;

    public bool HasWebhookSecret => WebhookSecret.Length > 0;

    public string? PortalConfigurationId { get; init; }

    public string HobbyPriceId { get; init; } = string.Empty;

    public string EnterprisePriceId { get; init; } = string.Empty;

    private string[] ConfiguredPrices => [.. new[] { ProPriceId, HobbyPriceId, EnterprisePriceId, ScalePriceId }.Where(static id => id.Length > 0)];

    public bool PriceIdsValid => IsValidPriceId(ProPriceId) && ConfiguredPrices.All(IsValidPriceId)
        && ConfiguredPrices.Distinct(StringComparer.Ordinal).Count() == ConfiguredPrices.Length;

    public bool IsConfigured => HasSecretKey && HasWebhookSecret && PriceIdsValid;

    public bool IsPartial =>
        !IsConfigured && (HasSecretKey || HasWebhookSecret || ConfiguredPrices.Length > 0);

    public IReadOnlyList<string> MissingPieces()
    {
        List<string> missing = [];
        if (!HasSecretKey)
        {
            missing.Add("TS_STRIPE_SECRET_KEY (or STRIPE_SECRET_KEY_FILE)");
        }

        if (!HasWebhookSecret)
        {
            missing.Add("TS_STRIPE_WEBHOOK_SECRET (or STRIPE_WEBHOOK_SECRET_FILE)");
        }

        if (!IsValidPriceId(ProPriceId))
        {
            missing.Add("TS_STRIPE_PRICE_PRO (a Stripe price_ id)");
        }

        if (!PriceIdsValid)
        {
            missing.Add("distinct valid Stripe price_ IDs for configured plans");
        }

        return missing;
    }

    public static bool IsValidPriceId(string priceId) =>
        priceId.Length is > 6 and <= 255
        && priceId.StartsWith(PriceIdPrefix, StringComparison.Ordinal)
        && priceId.AsSpan(PriceIdPrefix.Length).IndexOfAnyExcept(PriceIdCharacters) < 0;

    private static readonly System.Buffers.SearchValues<char> PriceIdCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");
}

public sealed record ServerConfig(
    string DataDirectory,
    int Port,
    string Region,
    string Node,
    string PublicUrl,
    byte[] MasterKey,
    IReadOnlyList<RegionPeer> Regions,
    OidcConfig Oidc,
    SocialProviderConfig Google,
    SocialProviderConfig GitHub,
    StripeConfig Stripe)
{
    public const int DefaultInternalPort = 8081;
    public const int MinimumMasterKeyLength = 32;
    public const string DefaultCloudflarePurgeApiBaseUrl = "https://api.cloudflare.com/client/v4";
    public const int DefaultReadCdnTtlSeconds = 60;
    public const int DefaultReadCdnSwrSeconds = 300;
    public const int DefaultEdgeReadTokenTtlSeconds = 300;
    public const int MinReadCdnTtlSeconds = 1;
    public const int MinReadCdnSwrSeconds = 0;
    public const int MinEdgeReadTokenTtlSeconds = 30;

    public const string LocalDevVariable = "TS_LOCAL_DEV";

    public const string UnixSocketVariable = "TS_UNIX_SOCKET";

    public const string UnixH2SocketVariable = "TS_UNIX_H2_SOCKET";

    public bool IsProduction { get; init; }
    public bool PublicUrlExplicit { get; init; }
    public bool IsLocalDev { get; init; }
    public PaymentProvidersConfig PaymentProviders { get; init; } = PaymentProvidersConfig.Empty;

    public bool AutomaticUsageBilling { get; init; }
    public bool PreviewUsageBilling { get; init; }

    public bool MasterKeyExplicit { get; init; }

    public string? InternalBind { get; init; }

    public int? InternalPort { get; init; }

    public string? PeersFile { get; init; }

    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    public IReadOnlyList<string> ListenUrls { get; init; } = [];

    public string? UnixSocket { get; init; }

    public string? UnixH2Socket { get; init; }

    public string PlatformOwnerEmail { get; init; } = string.Empty;

    public const string PlatformSplitVariable = "TS_PLATFORM_SPLIT";

    public bool PlatformSplit { get; init; }

    public string? CloudflareZoneId { get; init; }

    public string? CloudflarePurgeToken { get; init; }

    public string CloudflarePurgeApiBaseUrl { get; init; } = DefaultCloudflarePurgeApiBaseUrl;

    public string? EdgeReadSigningKey { get; init; }

    public int ReadCdnTtlSeconds { get; init; } = DefaultReadCdnTtlSeconds;

    public int ReadCdnSwrSeconds { get; init; } = DefaultReadCdnSwrSeconds;

    public int EdgeReadTokenTtlSeconds { get; init; } = DefaultEdgeReadTokenTtlSeconds;

    public bool CloudflarePurgeEnabled =>
        CloudflareZoneId is { Length: > 0 } && CloudflarePurgeToken is { Length: > 0 };

    public bool CloudflarePurgePartial =>
        (CloudflareZoneId is { Length: > 0 }) != (CloudflarePurgeToken is { Length: > 0 });

    public bool EdgeReadAuthEnabled => EdgeReadSigningKey is { Length: > 0 };

    public bool PublicUrlIsHttps => PublicUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public const long MaxReplicableDocumentBytes =
        (ReplicationCompression.MaxControlBytes - ReplicationCompression.PullEnvelopeReserveBytes) / ReplicationCompression.MaxEncodedBytesPerDocumentByte;

    public static ServerConfig FromEnvironment()
    {
        var maxDocumentBytes = DocumentEngine.ReadMaxDocumentBytes();
        if (maxDocumentBytes > MaxReplicableDocumentBytes)
        {
            throw new InvalidOperationException(
                $"{DocumentEngine.MaxDocumentBytesVariable} is {maxDocumentBytes.ToString(CultureInfo.InvariantCulture)} bytes; the maximum is {MaxReplicableDocumentBytes.ToString(CultureInfo.InvariantCulture)} bytes, because one document op can take {ReplicationCompression.MaxEncodedBytesPerDocumentByte.ToString(CultureInfo.InvariantCulture)} wire bytes per document byte and must fit in the {ReplicationCompression.MaxControlBytes.ToString(CultureInfo.InvariantCulture)}-byte replication limit beside a {ReplicationCompression.PullEnvelopeReserveBytes.ToString(CultureInfo.InvariantCulture)}-byte envelope reserve.");
        }

        var dataDir = Environment.GetEnvironmentVariable("TS_DATA_DIR") is { Length: > 0 } dir
            ? Path.GetFullPath(dir)
            : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".terrascale-data"));

        var (port, resolvedInternalBind, internalPort, listenUrls) = ReadListeners();
        var unixSocket = ReadOptionalFullPath(UnixSocketVariable);
        var unixH2Socket = ReadOptionalFullPath(UnixH2SocketVariable);
        if (unixSocket is not null && unixH2Socket is not null && string.Equals(unixSocket, unixH2Socket, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{UnixH2SocketVariable} must differ from {UnixSocketVariable}.");
        }
        var region = Environment.GetEnvironmentVariable("TS_REGION") is { Length: > 0 } r ? r : "local";
        var node = Environment.GetEnvironmentVariable("TS_NODE") is { Length: > 0 } n ? n : $"{region}-1";
        var explicitPublicUrl = Environment.GetEnvironmentVariable("TS_PUBLIC_URL") is { Length: > 0 } u ? ValidatePublicUrl(u.Trim().TrimEnd('/')) : null;
        var publicUrl = explicitPublicUrl ?? $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}";

        var isProduction = DetectProduction(publicUrl);
        var masterKeySecret = ReadSecret(["TS_MASTER_KEY"], ["TS_MASTER_KEY_FILE"]);
        var masterKey = LoadOrCreateMasterKey(dataDir, masterKeySecret, isProduction);
        var regions = ParseRegions(region, node, publicUrl);
        var oidc = new OidcConfig(
            Environment.GetEnvironmentVariable("TS_OIDC_ISSUER") is { Length: > 0 } issuer ? issuer.TrimEnd('/') : publicUrl,
            TimeSpan.FromHours(1),
            TimeSpan.FromDays(30),
            TimeSpan.FromMinutes(10));
        var google = new SocialProviderConfig(
            ReadSecret(["TS_GOOGLE_CLIENT_ID", "TS_OAUTH_GOOGLE_CLIENT_ID"], ["TS_GOOGLE_CLIENT_ID_FILE", "TS_OAUTH_GOOGLE_CLIENT_ID_FILE"], allowEmpty: true),
            ReadSecret(
                ["TS_GOOGLE_CLIENT_SECRET", "TS_OAUTH_GOOGLE_CLIENT_SECRET"],
                ["TS_GOOGLE_CLIENT_SECRET_FILE", "TS_OAUTH_GOOGLE_CLIENT_SECRET_FILE"],
                allowEmpty: true));
        var gitHub = new SocialProviderConfig(
            ReadSecret(["TS_GITHUB_CLIENT_ID", "TS_OAUTH_GITHUB_CLIENT_ID"], ["TS_GITHUB_CLIENT_ID_FILE", "TS_OAUTH_GITHUB_CLIENT_ID_FILE"], allowEmpty: true),
            ReadSecret(
                ["TS_GITHUB_CLIENT_SECRET", "TS_OAUTH_GITHUB_CLIENT_SECRET"],
                ["TS_GITHUB_CLIENT_SECRET_FILE", "TS_OAUTH_GITHUB_CLIENT_SECRET_FILE"],
                allowEmpty: true));
        var stripe = new StripeConfig(
            ReadSecret(["TS_STRIPE_SECRET_KEY", "STRIPE_SECRET_KEY"], ["TS_STRIPE_SECRET_KEY_FILE", "STRIPE_SECRET_KEY_FILE"], allowEmpty: true),
            ReadSecret(["TS_STRIPE_WEBHOOK_SECRET", "STRIPE_WEBHOOK_SECRET"], ["TS_STRIPE_WEBHOOK_SECRET_FILE", "STRIPE_WEBHOOK_SECRET_FILE"], allowEmpty: true),
            ReadSecret(["TS_STRIPE_PRICE_PRO", "STRIPE_PRICE_PRO"], ["TS_STRIPE_PRICE_PRO_FILE", "STRIPE_PRICE_PRO_FILE"], allowEmpty: true),
            ReadSecret(["TS_STRIPE_PRICE_SCALE", "STRIPE_PRICE_SCALE"], ["TS_STRIPE_PRICE_SCALE_FILE", "STRIPE_PRICE_SCALE_FILE"], allowEmpty: true))
        {
            PortalConfigurationId = Environment.GetEnvironmentVariable("TS_STRIPE_PORTAL_CONFIGURATION")?.Trim() is { Length: > 0 } portalId ? portalId : null,
            HobbyPriceId = ReadSecret(["TS_STRIPE_PRICE_HOBBY", "STRIPE_PRICE_HOBBY"], ["TS_STRIPE_PRICE_HOBBY_FILE", "STRIPE_PRICE_HOBBY_FILE"], allowEmpty: true),
            EnterprisePriceId = ReadSecret(["TS_STRIPE_PRICE_ENTERPRISE", "STRIPE_PRICE_ENTERPRISE"], ["TS_STRIPE_PRICE_ENTERPRISE_FILE", "STRIPE_PRICE_ENTERPRISE_FILE"], allowEmpty: true),
            ApiBase = Environment.GetEnvironmentVariable("TS_STRIPE_API_BASE") is { Length: > 0 } apiBase
                ? ValidateStripeApiBase(apiBase.Trim().TrimEnd('/'))
                : StripeConfig.DefaultApiBase,
        };
        var paymentProviders = PaymentProvidersConfig.FromEnvironment(ReadSecret);

        var cloudflareZoneId = ReadCloudflareZoneId();
        var cloudflarePurgeToken = ReadSecret(["TS_CF_PURGE_TOKEN"], ["TS_CF_PURGE_TOKEN_FILE"], allowEmpty: true) is { Length: > 0 } cfPurgeToken
            ? cfPurgeToken
            : null;
        var cloudflarePurgeApiBaseUrl = Environment.GetEnvironmentVariable("TS_CF_PURGE_API_BASE_URL")?.Trim() is { Length: > 0 } cfPurgeBase
            ? ValidateCloudflarePurgeApiBaseUrl(cfPurgeBase.TrimEnd('/'))
            : DefaultCloudflarePurgeApiBaseUrl;
        var edgeReadSigningKey = ReadSecret(["TS_EDGE_READ_SIGNING_KEY"], ["TS_EDGE_READ_SIGNING_KEY_FILE"], allowEmpty: true) is { Length: > 0 } edgeKey
            ? edgeKey
            : null;
        var readCdnTtlSeconds = ReadMinInt("TS_READ_CDN_TTL_SECONDS", DefaultReadCdnTtlSeconds, MinReadCdnTtlSeconds);
        var readCdnSwrSeconds = ReadMinInt("TS_READ_CDN_SWR_SECONDS", DefaultReadCdnSwrSeconds, MinReadCdnSwrSeconds);
        var edgeReadTokenTtlSeconds = ReadMinInt("TS_EDGE_READ_TOKEN_TTL_SECONDS", DefaultEdgeReadTokenTtlSeconds, MinEdgeReadTokenTtlSeconds);

        return new ServerConfig(dataDir, port, region, node, publicUrl, masterKey, regions, oidc, google, gitHub, stripe)
        {
            PaymentProviders = paymentProviders,
            IsProduction = isProduction,
            PublicUrlExplicit = explicitPublicUrl is not null,
            AutomaticUsageBilling = stripe.IsConfigured && Environment.GetEnvironmentVariable("TS_REQUEST_OVERAGE_INVOICING") is null or "stripe",
            PreviewUsageBilling = !isProduction && Environment.GetEnvironmentVariable("TS_REQUEST_OVERAGE_INVOICING") == "preview",
            IsLocalDev = string.Equals(Environment.GetEnvironmentVariable(LocalDevVariable)?.Trim(), "true", StringComparison.OrdinalIgnoreCase),
            MasterKeyExplicit = masterKeySecret.Length > 0,
            InternalBind = resolvedInternalBind,
            InternalPort = internalPort,
            PeersFile = Environment.GetEnvironmentVariable("TS_PEERS_FILE") is { Length: > 0 } peersFile ? peersFile.Trim() : null,
            AllowedOrigins = ParseOrigins(Environment.GetEnvironmentVariable("TS_ALLOWED_ORIGINS")),
            ListenUrls = listenUrls,
            UnixSocket = unixSocket,
            UnixH2Socket = unixH2Socket,
            PlatformOwnerEmail = ReadPlatformOwnerEmail(),
            PlatformSplit = ReadPlatformSplit(),
            CloudflareZoneId = cloudflareZoneId,
            CloudflarePurgeToken = cloudflarePurgeToken,
            CloudflarePurgeApiBaseUrl = cloudflarePurgeApiBaseUrl,
            EdgeReadSigningKey = edgeReadSigningKey,
            ReadCdnTtlSeconds = readCdnTtlSeconds,
            ReadCdnSwrSeconds = readCdnSwrSeconds,
            EdgeReadTokenTtlSeconds = edgeReadTokenTtlSeconds,
        };
    }

    private static string? ReadOptionalFullPath(string name) =>
        Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } path ? Path.GetFullPath(path) : null;

    private static bool ReadPlatformSplit() =>
        Environment.GetEnvironmentVariable(PlatformSplitVariable)?.Trim().ToLowerInvariant() switch
        {
            null or "" or "false" or "0" => false,
            "true" or "1" => true,
            { } other => throw new InvalidOperationException($"{PlatformSplitVariable} '{other}' must be true or false."),
        };

    private static string ReadPlatformOwnerEmail() =>
        Environment.GetEnvironmentVariable("TS_PLATFORM_OWNER_EMAIL")?.Trim() is { Length: > 0 } email
            ? email.ToLowerInvariant()
            : string.Empty;

    private static readonly Lock EmptySecretGate = new();

    private static readonly List<string> EmptySecretWarnings = [];

    public static IReadOnlyList<string> IgnoredEmptySecretWarnings
    {
        get
        {
            lock (EmptySecretGate)
            {
                return [.. EmptySecretWarnings];
            }
        }
    }

    public static string ReadSecret(IReadOnlyList<string> envNames, IReadOnlyList<string> fileEnvNames, bool allowEmpty = false)
    {
        ArgumentNullException.ThrowIfNull(envNames);
        ArgumentNullException.ThrowIfNull(fileEnvNames);
        string? fromFile = null;
        foreach (var fileEnvName in fileEnvNames)
        {
            if (Environment.GetEnvironmentVariable(fileEnvName) is not { Length: > 0 } rawPath)
            {
                continue;
            }

            var path = rawPath.Trim();
            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"{fileEnvName} points to '{path}', which does not exist.");
            }

            var content = File.ReadAllText(path).Trim();
            if (content.Length == 0)
            {
                if (!allowEmpty)
                {
                    throw new InvalidOperationException($"{fileEnvName} points to '{path}', which is empty.");
                }

                lock (EmptySecretGate)
                {
                    EmptySecretWarnings.Add($"{fileEnvName} points to '{path}', which is empty; the optional secret is treated as unset.");
                }

                continue;
            }

            fromFile ??= content;
        }

        if (fromFile is not null)
        {
            return fromFile;
        }

        foreach (var envName in envNames)
        {
            if (Environment.GetEnvironmentVariable(envName) is { Length: > 0 } value && value.Trim() is { Length: > 0 } trimmed)
            {
                return trimmed;
            }
        }

        return string.Empty;
    }

    public static bool IsLoopbackUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback
            || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
    }

    private static bool DetectProduction(string publicUrl) =>
        !(IsLoopbackUrl(publicUrl) && LocalDevelopmentRequested());

    private static bool LocalDevelopmentRequested()
    {
        var localDev = Environment.GetEnvironmentVariable(LocalDevVariable)?.Trim();
        var requested = localDev switch
        {
            null or "" => false,
            _ when string.Equals(localDev, "true", StringComparison.OrdinalIgnoreCase) => true,
            _ when string.Equals(localDev, "false", StringComparison.OrdinalIgnoreCase) => false,
            _ => throw new InvalidOperationException($"{LocalDevVariable} must be 'true' or 'false', not '{localDev}'."),
        };
        return requested
            || string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")?.Trim(), "Development", StringComparison.OrdinalIgnoreCase);
    }

    private static string ValidatePublicUrl(string raw) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && uri.UserInfo.Length == 0
        && uri.Query.Length == 0
        && uri.Fragment.Length == 0
            ? raw
            : throw new InvalidOperationException($"TS_PUBLIC_URL '{raw}' must be an absolute http(s) URL without credentials, query or fragment.");

    private static string ValidateStripeApiBase(string raw) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var uri)
        && (uri.Scheme == "https" || (uri.Scheme == "http" && IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address)))
        && uri.UserInfo.Length == 0
        && uri.Query.Length == 0
        && uri.Fragment.Length == 0
            ? raw
            : throw new InvalidOperationException($"TS_STRIPE_API_BASE '{raw}' must be an https URL, or an http URL on a loopback IP address, without credentials, query or fragment.");

    private static string? ReadCloudflareZoneId()
    {
        var raw = Environment.GetEnvironmentVariable("TS_CF_ZONE_ID")?.Trim();
        if (raw is not { Length: > 0 })
        {
            return null;
        }

        if (raw.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '/'))
        {
            throw new InvalidOperationException("TS_CF_ZONE_ID contains invalid characters.");
        }

        return raw;
    }

    private static string ValidateCloudflarePurgeApiBaseUrl(string raw) =>
        Uri.TryCreate(raw, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && IsLoopbackUrl(raw)))
        && uri.UserInfo.Length == 0
        && uri.Query.Length == 0
        && uri.Fragment.Length == 0
            ? raw
            : throw new InvalidOperationException($"TS_CF_PURGE_API_BASE_URL '{raw}' must be an https URL, or an http URL on a loopback host, without credentials, query or fragment.");

    private static int ReadMinInt(string name, int fallback, int min)
    {
        var raw = Environment.GetEnvironmentVariable(name)?.Trim();
        if (raw is not { Length: > 0 })
        {
            return fallback;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= min
            ? parsed
            : throw new InvalidOperationException($"{name} '{raw}' must be an integer >= {min.ToString(CultureInfo.InvariantCulture)}.");
    }

    private static int? ReadPort(string name) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
        && parsed is > 0 and <= 65535
            ? parsed
            : null;

    internal static (int Port, string? InternalBind, int? InternalPort, string[] Urls) ReadListeners()
    {
        var port = Environment.GetEnvironmentVariable("TS_PORT") is { Length: > 0 } rawPort
            ? ReadPort("TS_PORT") ?? throw new InvalidOperationException($"TS_PORT '{rawPort}' is not a valid TCP port.")
            : 8080;

        var internalBind = Environment.GetEnvironmentVariable("TS_INTERNAL_BIND") is { Length: > 0 } bind ? bind.Trim() : null;
        var internalPortRaw = Environment.GetEnvironmentVariable("TS_INTERNAL_PORT");
        int? internalPort = null;
        if (internalPortRaw is { Length: > 0 })
        {
            internalPort = ReadPort("TS_INTERNAL_PORT")
                ?? throw new InvalidOperationException($"TS_INTERNAL_PORT '{internalPortRaw}' is not a valid TCP port.");
        }
        else if (internalBind is not null)
        {
            internalPort = DefaultInternalPort;
        }

        if (internalPort == port)
        {
            throw new InvalidOperationException($"TS_INTERNAL_PORT ({port.ToString(CultureInfo.InvariantCulture)}) must differ from TS_PORT.");
        }

        var resolvedInternalBind = internalPort is null ? null : internalBind ?? "0.0.0.0";
        var listenUrls = BuildListenUrls(port, resolvedInternalBind, internalPort);
        return (port, resolvedInternalBind, internalPort, listenUrls);
    }

    private static string[] BuildListenUrls(int port, string? internalBind, int? internalPort)
    {
        var publicUrl = $"http://0.0.0.0:{port.ToString(CultureInfo.InvariantCulture)}";
        if (internalPort is not { } internalPortValue)
        {
            return [publicUrl];
        }

        return [publicUrl, BuildInternalListenUrl(internalBind ?? "0.0.0.0", internalPortValue)];
    }

    private static string BuildInternalListenUrl(string bind, int port)
    {
        var portText = port.ToString(CultureInfo.InvariantCulture);
        if (string.Equals(bind, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return $"http://localhost:{portText}";
        }

        if (bind is "*" or "+")
        {
            return $"http://0.0.0.0:{portText}";
        }

        if (!IPAddress.TryParse(bind.Trim('[', ']'), out var parsed))
        {
            throw new InvalidOperationException($"TS_INTERNAL_BIND '{bind}' must be an IP address, '*' or 'localhost'.");
        }

        return parsed.AddressFamily == AddressFamily.InterNetworkV6
            ? $"http://[{parsed}]:{portText}"
            : $"http://{parsed}:{portText}";
    }

    private static string[] ParseOrigins(string? raw)
    {
        if (raw is not { Length: > 0 })
        {
            return [];
        }

        List<string> origins = [];
        foreach (var entry in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(entry, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https")
                || uri.AbsolutePath is not ("/" or "")
                || uri.Query.Length > 0
                || uri.UserInfo.Length > 0)
            {
                throw new InvalidOperationException($"TS_ALLOWED_ORIGINS contains an invalid origin: '{entry}'.");
            }

            var origin = uri.GetLeftPart(UriPartial.Authority);
            if (!origins.Contains(origin, StringComparer.OrdinalIgnoreCase))
            {
                origins.Add(origin);
            }
        }

        return [.. origins];
    }

    private static byte[] LoadOrCreateMasterKey(string dataDir, string explicitKey, bool isProduction)
    {
        if (explicitKey.Length > 0)
        {
            if (explicitKey.Length < MinimumMasterKeyLength)
            {
                throw new InvalidOperationException(
                    $"TS_MASTER_KEY must be at least {MinimumMasterKeyLength.ToString(CultureInfo.InvariantCulture)} characters of high-entropy secret material.");
            }

            return SHA256.HashData(Encoding.UTF8.GetBytes(explicitKey));
        }

        if (isProduction)
        {
            return [];
        }

        Directory.CreateDirectory(dataDir);
        var persistedPath = Path.Combine(dataDir, ".master.key");
        if (File.Exists(persistedPath))
        {
            var existing = File.ReadAllBytes(persistedPath);
            if (existing.Length != 32)
            {
                throw new InvalidOperationException(
                    $"{persistedPath} holds {existing.Length.ToString(CultureInfo.InvariantCulture)} bytes instead of a 32-byte master key; restore it from backup or set TS_MASTER_KEY_FILE. It is never regenerated, because secrets encrypted under it would become unreadable.");
            }

            RestrictToOwner(persistedPath);
            return existing;
        }

        var generated = RandomNumberGenerator.GetBytes(32);
        WriteOwnerOnly(persistedPath, generated);
        return generated;
    }

    private static void WriteOwnerOnly(string path, byte[] content)
    {
        var temporary = path + ".tmp";
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, options))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        RestrictToOwner(temporary);
        File.Move(temporary, path, overwrite: true);
    }

    private static void RestrictToOwner(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static List<RegionPeer> ParseRegions(string localRegion, string localNode, string localUrl)
    {
        var list = new List<RegionPeer>
        {
            new(localRegion, localNode, localUrl, "healthy"),
        };

        if (Environment.GetEnvironmentVariable("TS_PEERS") is not { Length: > 0 } raw)
        {
            return list;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal) { localNode };
        foreach (var peer in PeerListParser.ParsePeers(raw))
        {
            if (string.Equals(peer.Url, localUrl, StringComparison.OrdinalIgnoreCase) || !seen.Add(peer.Node))
            {
                continue;
            }

            list.Add(new RegionPeer(peer.Region, peer.Node, peer.Url, "healthy"));
        }

        return list;
    }
}

public readonly record struct ProductionConfigValid(IReadOnlyList<string> Warnings);

public readonly record struct ProductionConfigInvalid(IReadOnlyList<string> Problems);

public readonly union ProductionConfigOutcome(ProductionConfigValid, ProductionConfigInvalid);

public static class ProductionConfigValidator
{
    public static ProductionConfigValid ValidateOrThrow(ServerConfig config, bool trustAllProxies) =>
        Validate(config, trustAllProxies) switch
        {
            ProductionConfigValid valid => valid,
            ProductionConfigInvalid invalid => throw new InvalidOperationException(
                "Production configuration is incomplete:" + Environment.NewLine + "  - " + string.Join(Environment.NewLine + "  - ", invalid.Problems)),
        };

    public static ProductionConfigOutcome Validate(ServerConfig config, bool trustAllProxies)
    {
        ArgumentNullException.ThrowIfNull(config);
        var warnings = OptionalIntegrationWarnings(config);
        if (!config.IsProduction)
        {
            return new ProductionConfigValid(warnings);
        }

        List<string> problems = [];
        if (!config.PublicUrlExplicit)
        {
            problems.Add($"TS_PUBLIC_URL must be set to this node's public https URL in production; for local development on a loopback URL set {ServerConfig.LocalDevVariable}=true.");
        }
        else if (!config.PublicUrlIsHttps || ServerConfig.IsLoopbackUrl(config.PublicUrl))
        {
            problems.Add($"TS_PUBLIC_URL '{config.PublicUrl}' must be a non-loopback https URL in production; for local development on a loopback URL set {ServerConfig.LocalDevVariable}=true.");
        }
        else if (!config.EdgeReadAuthEnabled
            && Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var origin)
            && string.Equals(origin.IdnHost, "terrascale.tech", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("Hosted Free Read CDN requires TS_EDGE_READ_SIGNING_KEY or TS_EDGE_READ_SIGNING_KEY_FILE.");
        }

        if (!config.Oidc.Issuer.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"TS_OIDC_ISSUER '{config.Oidc.Issuer}' must be an https URL in production.");
        }

        if (!config.MasterKeyExplicit)
        {
            problems.Add("TS_MASTER_KEY or TS_MASTER_KEY_FILE must be set explicitly in production.");
        }

        if (config.PeersFile is { } peersFile && PeersFileProblem(peersFile) is { } peersProblem)
        {
            problems.Add(peersProblem);
        }

        if (trustAllProxies)
        {
            problems.Add("TS_TRUSTED_PROXIES='*' is not allowed in production; list the edge proxy addresses or CIDR networks.");
        }

        if (!string.Equals(config.Stripe.ApiBase, StripeConfig.DefaultApiBase, StringComparison.Ordinal))
        {
            problems.Add($"TS_STRIPE_API_BASE must be unset or exactly {StripeConfig.DefaultApiBase} in production; another Stripe API base is only for local development with {ServerConfig.LocalDevVariable}=true.");
        }

        config.PaymentProviders.AppendProductionProblems(problems);

        if (WebhookConfig.ReadAllowLoopback())
        {
            problems.Add($"{WebhookConfig.AllowLoopbackVariable} is not allowed in production; webhooks must not reach loopback addresses outside local development.");
        }

        if (!config.CloudflarePurgeApiBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"TS_CF_PURGE_API_BASE_URL '{config.CloudflarePurgeApiBaseUrl}' must be an https URL in production.");
        }

        return problems.Count == 0 ? new ProductionConfigValid(warnings) : new ProductionConfigInvalid(problems);
    }

    public static IReadOnlyList<string> OptionalIntegrationWarnings(ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        List<string> warnings = [];
        if (config.Stripe.IsPartial)
        {
            warnings.Add($"Stripe billing is disabled because it is partially configured; set {string.Join(", ", config.Stripe.MissingPieces())}.");
        }

        config.PaymentProviders.AppendOptionalWarnings(warnings);

        if (config.Google.IsPartial)
        {
            warnings.Add(SocialProviderWarning("Google", "GOOGLE", config.Google));
        }

        if (config.GitHub.IsPartial)
        {
            warnings.Add(SocialProviderWarning("GitHub", "GITHUB", config.GitHub));
        }

        if (config.CloudflarePurgePartial)
        {
            var missing = config.CloudflareZoneId is not { Length: > 0 }
                ? "TS_CF_ZONE_ID"
                : "TS_CF_PURGE_TOKEN (or TS_CF_PURGE_TOKEN_FILE)";
            warnings.Add($"Cloudflare CDN cache purge is disabled because it is partially configured; set {missing}.");
        }

        return warnings;
    }

    private static string SocialProviderWarning(string displayName, string envName, SocialProviderConfig provider)
    {
        var missing = provider.ClientId.Length == 0
            ? $"TS_OAUTH_{envName}_CLIENT_ID (or TS_{envName}_CLIENT_ID)"
            : $"TS_OAUTH_{envName}_CLIENT_SECRET_FILE (or TS_{envName}_CLIENT_SECRET)";
        return $"{displayName} OAuth is disabled because it is partially configured; set {missing}.";
    }

    private static string? PeersFileProblem(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return null;
        }
        catch (FileNotFoundException)
        {
            return $"TS_PEERS_FILE '{path}' does not exist.";
        }
        catch (DirectoryNotFoundException)
        {
            return $"TS_PEERS_FILE '{path}' does not exist.";
        }
        catch (UnauthorizedAccessException)
        {
            return $"TS_PEERS_FILE '{path}' is not readable by the server process.";
        }
        catch (IOException exception)
        {
            return $"TS_PEERS_FILE '{path}' could not be read: {exception.GetType().Name}.";
        }
    }
}
