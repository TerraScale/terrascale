using System.Collections.Frozen;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.StaticAssets;

namespace TerraScale.Dashboard.Runtime;

public sealed class DashboardAssets(IServiceProvider services)
{
    public const string DatastarScript = "datastar.js";

    private const string LabelProperty = "label";
    private const string FingerprintProperty = "fingerprint";

    private static readonly JsonSerializerOptions ImportMapJson = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        Encoder = JavaScriptEncoder.Default,
    };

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

    public string ImportMap(params ReadOnlySpan<string> labels)
    {
        var imports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var label in labels)
        {
            var key = "/" + label.TrimStart('/');
            var url = Url(label);
            if (!string.Equals(key, url, StringComparison.Ordinal))
            {
                imports[key] = url;
            }
        }

        return JsonSerializer.Serialize(new Dictionary<string, object>(StringComparer.Ordinal) { ["imports"] = imports }, ImportMapJson);
    }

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
