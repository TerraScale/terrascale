using System.Collections.Frozen;
using Microsoft.AspNetCore.StaticAssets;

namespace TerraScale.Ui.Runtime;

public sealed class DashboardAssets(IServiceProvider services)
{
    public static IReadOnlyList<string> CoreStylesheets { get; } = Array.AsReadOnly<string>(
    [
        "tokens.css", "core.css", "app.css", "components.css", "components-navigation.css",
        "components-settings.css", "components-metrics.css", "components-auth.css", "components-feedback.css",
        "components-dialog.css",
    ]);

    public const string Datastar = "vendor/datastar/datastar.js";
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
