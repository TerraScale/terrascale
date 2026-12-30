using System.Collections.Frozen;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

internal sealed class SharedAssetMounts(SharedAssetCache cache)
{
    private static readonly IReadOnlyDictionary<string, string> Empty = FrozenDictionary<string, string>.Empty;

    public IReadOnlyDictionary<string, string> Describe(AppManifest manifest, string projectId)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.SharedAssets.Count == 0 || !AppOrigins.IsValidProjectId(projectId))
        {
            return Empty;
        }

        Dictionary<string, string>? result = null;
        var bindings = manifest.SharedAssets;
        for (var i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            if (!AppOrigins.IsValidName(binding.Bundle) || !SharedAssetDigest.IsValidBundlePath(binding.Path))
            {
                continue;
            }

            var key = new SharedAssetBundleKey(projectId, binding.Bundle);
            if (cache.TryGetCurrent(key, out var ready) && ready is not null)
            {
                result ??= new Dictionary<string, string>(bindings.Count, StringComparer.Ordinal);
                result[binding.Bundle] = $"{binding.Path}/v/{ready.ShortVersion}";
            }
        }

        return result ?? Empty;
    }
}
