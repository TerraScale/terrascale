using System.Collections.Frozen;
using Microsoft.AspNetCore.StaticAssets;

namespace TerraScale.Dashboard.Runtime;

public sealed class DashboardAssets(IServiceProvider services)
{
    public const string DatastarCdnOrigin = "https://cdn.jsdelivr.net";
    public const string DatastarCdnUrl = "https://cdn.jsdelivr.net/gh/starfederation/datastar@v1.0.5/bundles/datastar.js";
    public const string DatastarCdnIntegrity = "sha384-I5ZBss7tGk4woQRId7UUph5fK/sRNd610VQSd68g7pwCBr4VnUB9GwSvBez2roGF";

    private const string LabelProperty = "label";
    private const string FingerprintProperty = "fingerprint";

    private readonly Lock gate = new();
    private FrozenDictionary<string, string>? routes;

    public string this[string label] => Url(label);

    public string Url(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var key = label.TrimStart('/');
        return Routes().TryGetValue(key, out var route) ? route : "/" + key;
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
