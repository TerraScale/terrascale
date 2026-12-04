using System.Globalization;
using System.Security.Cryptography;

namespace TerraScale.Server;

public sealed record RegionPeer(
    string Region,
    string Name,
    string Url,
    string Status);

public sealed record OidcConfig(
    string Issuer,
    TimeSpan AccessTokenLifetime,
    TimeSpan RefreshTokenLifetime,
    TimeSpan AuthCodeLifetime);

public sealed record SocialProviderConfig(string ClientId, string ClientSecret)
{
    public bool IsConfigured => ClientId.Length > 0 && ClientSecret.Length > 0;
}

public sealed record StripeConfig(string SecretKey, string WebhookSecret, string ProPriceId, string ScalePriceId)
{
    public bool IsConfigured => SecretKey.Length > 0;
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
    public static ServerConfig FromEnvironment()
    {
        var dataDir = Environment.GetEnvironmentVariable("TS_DATA_DIR") is { Length: > 0 } dir
            ? Path.GetFullPath(dir)
            : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".terrascale-data"));

        var port = int.TryParse(Environment.GetEnvironmentVariable("TS_PORT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort) && parsedPort is > 0 and <= 65535
            ? parsedPort
            : 8080;

        var region = Environment.GetEnvironmentVariable("TS_REGION") is { Length: > 0 } r ? r : "local";
        var node = Environment.GetEnvironmentVariable("TS_NODE") is { Length: > 0 } n ? n : $"{region}-1";
        var publicUrl = Environment.GetEnvironmentVariable("TS_PUBLIC_URL") is { Length: > 0 } u
            ? u.TrimEnd('/')
            : $"http://127.0.0.1:{port}";

        var masterKey = LoadOrCreateMasterKey(dataDir);
        var regions = ParseRegions(region, publicUrl);
        var oidc = new OidcConfig(
            Environment.GetEnvironmentVariable("TS_OIDC_ISSUER") is { Length: > 0 } issuer ? issuer.TrimEnd('/') : publicUrl,
            TimeSpan.FromHours(1),
            TimeSpan.FromDays(30),
            TimeSpan.FromMinutes(10));
        var google = new SocialProviderConfig(ReadOptional("TS_GOOGLE_CLIENT_ID"), ReadOptional("TS_GOOGLE_CLIENT_SECRET"));
        var gitHub = new SocialProviderConfig(ReadOptional("TS_GITHUB_CLIENT_ID"), ReadOptional("TS_GITHUB_CLIENT_SECRET"));
        var stripe = new StripeConfig(
            ReadOptional("TS_STRIPE_SECRET_KEY"),
            ReadOptional("TS_STRIPE_WEBHOOK_SECRET"),
            ReadOptional("TS_STRIPE_PRICE_PRO"),
            ReadOptional("TS_STRIPE_PRICE_SCALE"));
        return new ServerConfig(dataDir, port, region, node, publicUrl, masterKey, regions, oidc, google, gitHub, stripe);
    }

    private static string ReadOptional(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : string.Empty;

    private static byte[] LoadOrCreateMasterKey(string dataDir)
    {
        if (Environment.GetEnvironmentVariable("TS_MASTER_KEY") is { Length: > 0 } envKey)
        {
            return SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(envKey));
        }

        if (Environment.GetEnvironmentVariable("TS_MASTER_KEY_FILE") is { Length: > 0 } keyFile && File.Exists(keyFile))
        {
            var content = File.ReadAllText(keyFile).Trim();
            if (content.Length > 0)
            {
                return SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content));
            }
        }

        Directory.CreateDirectory(dataDir);
        var persistedPath = Path.Combine(dataDir, ".master.key");
        if (File.Exists(persistedPath))
        {
            var existing = File.ReadAllBytes(persistedPath);
            if (existing.Length == 32)
            {
                return existing;
            }
        }

        var generated = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(persistedPath, generated);
        return generated;
    }

    private static List<RegionPeer> ParseRegions(string localRegion, string localUrl)
    {
        var raw = Environment.GetEnvironmentVariable("TS_PEERS");
        var list = new List<RegionPeer>
        {
            new(localRegion, localRegion, localUrl, "healthy"),
        };

        if (raw is { Length: > 0 })
        {
            var entries = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < entries.Length; i++)
            {
                var parts = entries[i].Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0 && parts[0] != localRegion)
                {
                    list.Add(new RegionPeer(parts[0], parts[0], parts[1].TrimEnd('/'), "healthy"));
                }
            }
        }

        return list;
    }
}
