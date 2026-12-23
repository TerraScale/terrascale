using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticAssets;

namespace TerraScale.Ui.Runtime;

public sealed partial class DashboardAssets(IServiceProvider services)
{
    public static IReadOnlyList<string> CoreStylesheets { get; } = Array.AsReadOnly<string>(
    [
        "tokens.css", "core.css", "app.css", "components.css", "components-navigation.css",
        "components-settings.css", "components-metrics.css", "components-auth.css", "components-feedback.css",
        "components-dialog.css", "components-lists.css", "components-touch.css",
    ]);

    public const string Datastar = "vendor/datastar/datastar.js";
    public const string BrowserLight = "browser-light.css";
    public const string FaviconIco = "favicon.ico";
    public const string AppleTouchIcon = "apple-touch-icon.png";
    public const string WebManifest = "site.webmanifest";
    public const string OgCard = "assets/og-card.png";
    public const string Icon192 = "assets/icon-192.png";
    public const string Icon512 = "assets/icon-512.png";

    private static readonly Uri DefaultPublicOrigin = new("https://terrascale.tech/", UriKind.Absolute);

    private const string LabelProperty = "label";
    private const string FingerprintProperty = "fingerprint";

    private readonly Lock gate = new();
    private FrozenDictionary<string, string>? routes;
    private FrozenSet<string>? current;
    private string? version;

    public string this[string label] => Url(label);

    public Uri PublicOrigin => services.GetService<DashboardOptions>()?.PublicUri ?? DefaultPublicOrigin;

    public string Url(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var key = label.TrimStart('/');
        return Routes().TryGetValue(key, out var route) ? route : "/" + key;
    }

    public string AbsoluteUrl(string label, Uri? origin = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (Uri.TryCreate(label, UriKind.Absolute, out var absolute))
        {
            return absolute.AbsoluteUri;
        }

        return new Uri(origin ?? PublicOrigin, Url(label)).AbsoluteUri;
    }

    public string AbsoluteStableUrl(string label, Uri? origin = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (Uri.TryCreate(label, UriKind.Absolute, out var absolute))
        {
            return absolute.AbsoluteUri;
        }

        return new Uri(origin ?? PublicOrigin, "/" + label.TrimStart('/')).AbsoluteUri;
    }

    public bool IsFingerprinted(string label) => Routes().ContainsKey(label.TrimStart('/'));

    public string Version
    {
        get
        {
            if (version is { } known)
            {
                return known;
            }

            var joined = string.Join('\n', Routes().Values.Where(IsCode).Order(StringComparer.Ordinal));
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(joined)))[..12];
            var stamped = $"{BuildTime()}-{hash}";
            version = stamped;
            return stamped;
        }
    }

    private static long BuildTime() =>
        long.TryParse(System.Environment.GetEnvironmentVariable("TS_BUILD_TIME"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ? seconds : 0;

    public StaleAsset Stale(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (FingerprintedName().Match(path) is not { Success: true } match)
        {
            return new NotFingerprinted();
        }

        if (Current().Contains(path))
        {
            return new CurrentAsset();
        }

        var label = match.Groups["dir"].Value + match.Groups["name"].Value + "." + match.Groups["ext"].Value;
        return Routes().TryGetValue(label.TrimStart('/'), out var route) ? new OlderOrNewerAsset(route) : new UnknownAsset();
    }

    private static bool IsCode(string route) =>
        route.EndsWith(".js", StringComparison.Ordinal) || route.EndsWith(".css", StringComparison.Ordinal);

    private FrozenSet<string> Current()
    {
        if (current is { } known)
        {
            return known;
        }

        var resolved = Routes().Values.ToFrozenSet(StringComparer.Ordinal);
        current = resolved;
        return resolved;
    }

    [GeneratedRegex(@"^(?<dir>/(?:[^/]+/)*)(?<name>[^/]+)\.(?<fingerprint>[a-z0-9]{10})\.(?<ext>[A-Za-z0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintedName();

    private FrozenDictionary<string, string> Routes()
    {
        if (routes is { } known)
        {
            return known;
        }

        lock (gate)
        {
            if (routes is { } loaded)
            {
                return loaded;
            }

            var resolved = Load();
            routes = resolved;
            return resolved;
        }
    }

    private FrozenDictionary<string, string> Load()
    {
        if (services.GetService(typeof(EndpointDataSource)) is not EndpointDataSource source)
        {
            return FrozenDictionary<string, string>.Empty;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var endpoint in source.Endpoints)
        {
            if (endpoint.Metadata.GetMetadata<StaticAssetDescriptor>() is not { } descriptor || descriptor.Selectors.Count > 0)
            {
                continue;
            }

            string? label = null;
            var fingerprinted = false;
            foreach (var property in descriptor.Properties)
            {
                if (string.Equals(property.Name, LabelProperty, StringComparison.Ordinal))
                {
                    label = property.Value;
                }
                else if (string.Equals(property.Name, FingerprintProperty, StringComparison.Ordinal))
                {
                    fingerprinted = true;
                }
            }

            if (fingerprinted && label is { Length: > 0 })
            {
                map[label] = "/" + descriptor.Route.TrimStart('/');
            }
        }

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

public readonly record struct NotFingerprinted;

public readonly record struct CurrentAsset;

public readonly record struct OlderOrNewerAsset(string CurrentRoute);

public readonly record struct UnknownAsset;

public readonly union StaleAsset(NotFingerprinted, CurrentAsset, OlderOrNewerAsset, UnknownAsset);
