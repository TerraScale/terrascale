using System.Collections.Frozen;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli.Apps;

internal sealed record AppDevConfig(
    string? Build,
    string? DevBuild,
    IReadOnlyList<string> Watch,
    int? Port,
    IReadOnlyDictionary<string, string> SharedAssets,
    IReadOnlyList<string> Collections,
    IReadOnlyList<string> Secrets,
    string? Language,
    string? BuildDirectory,
    string? PreviewData = null)
{
    internal const string FileName = "terrascale.dev.json";

    internal static AppDevConfig Empty { get; } = new(null, null, [], null, new Dictionary<string, string>(StringComparer.Ordinal), [], [], null, null);
}

internal sealed record LoadedAppProject(
    string Directory,
    string ManifestPath,
    JsonElement RawManifest,
    AppManifest Manifest,
    string? ComponentRelativePath,
    AppDevConfig DevConfig);

internal readonly union LoadDevConfigResult(AppDevConfig, HostingError);

internal readonly union LoadAppProjectResult(LoadedAppProject, HostingError);

internal static class AppProjectLoader
{
    internal const string ManifestFileName = "terrascale.app.json";

    private static readonly FrozenSet<string> DevAllowedKeys = FrozenSet.Create(
        StringComparer.Ordinal, "build", "devBuild", "watch", "port", "sharedAssets", "collections", "localCollection", "language", "secrets", "buildDirectory", "previewData");

    private static readonly AppPlanLimits LocalValidationLimits = new(
        MaxApps: int.MaxValue,
        MemoryMb: 4096,
        Timeout: TimeSpan.FromMinutes(5),
        Concurrency: 1024,
        MaxUploadBytes: AppPlanLimits.DefaultUploadBytes);

    internal static async ValueTask<LoadAppProjectResult> LoadAsync(string directory, bool requireComponent, CancellationToken ct)
    {
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
        {
            return HostingError.Invalid($"App folder '{root}' was not found.");
        }

        var manifestPath = Path.Combine(root, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return HostingError.Invalid($"No {ManifestFileName} found in '{root}'. Create one or run ts new.");
        }

        JsonElement rawManifest;
        try
        {
            await using var stream = File.OpenRead(manifestPath);
            using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32,
            }, ct).ConfigureAwait(false);
            rawManifest = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return HostingError.Invalid($"Invalid JSON in {ManifestFileName}: {ex.Message}");
        }
        catch (IOException ex)
        {
            return HostingError.Invalid($"Could not read {ManifestFileName}: {ex.Message}");
        }

        var manifestResult = AppManifestReader.Read(rawManifest, LocalValidationLimits);
        var manifest = manifestResult switch
        {
            AppManifest parsed => parsed,
            HostingError err => (AppManifest?)null,
        };
        if (manifest is null)
        {
            var err = manifestResult switch
            {
                HostingError e => e,
                AppManifest => HostingError.Invalid("Invalid manifest."),
            };
            return HostingError.Invalid($"{ManifestFileName}: {err.Message}");
        }

        string? componentPath = null;
        if (rawManifest.TryGetProperty("component", out var compEl) && compEl.ValueKind == JsonValueKind.String)
        {
            componentPath = compEl.GetString();
        }

        if (requireComponent && string.IsNullOrWhiteSpace(componentPath))
        {
            return HostingError.Invalid($"{ManifestFileName} is missing \"component\". Set it to the path of your core WebAssembly module (for example \"dist/app.wasm\").");
        }

        var devResult = await LoadDevConfigAsync(root, ct).ConfigureAwait(false);
        return devResult switch
        {
            AppDevConfig devConfig => new LoadedAppProject(root, manifestPath, rawManifest, manifest, componentPath, devConfig),
            HostingError err => err,
        };
    }

    internal static async ValueTask<LoadDevConfigResult> LoadDevConfigAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, AppDevConfig.FileName);
        if (!File.Exists(path))
        {
            return AppDevConfig.Empty;
        }

        JsonElement root;
        try
        {
            await using var stream = File.OpenRead(path);
            using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16,
            }, ct).ConfigureAwait(false);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return HostingError.Invalid($"Invalid JSON in {AppDevConfig.FileName}: {ex.Message}");
        }
        catch (IOException ex)
        {
            return HostingError.Invalid($"Could not read {AppDevConfig.FileName}: {ex.Message}");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Invalid($"{AppDevConfig.FileName} must be a JSON object.");
        }

        foreach (var prop in root.EnumerateObject())
        {
            if (!DevAllowedKeys.Contains(prop.Name))
            {
                return HostingError.Invalid($"{AppDevConfig.FileName}.{prop.Name} is not a recognized key. Allowed keys: build, devBuild, watch, port, sharedAssets, collections, localCollection, language, secrets, buildDirectory, previewData.");
            }

            if (prop.Name is "build" or "devBuild" && prop.Value.ValueKind != JsonValueKind.Null
                && (prop.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prop.Value.GetString())))
            {
                return HostingError.Invalid($"{AppDevConfig.FileName}.{prop.Name} must be a non-empty command string.");
            }
        }

        var build = root.TryGetProperty("build", out var buildEl) ? buildEl.GetString() : null;
        var devBuild = root.TryGetProperty("devBuild", out var devBuildEl) ? devBuildEl.GetString() : null;

        var watch = new List<string>();
        if (root.TryGetProperty("watch", out var watchEl) && watchEl.ValueKind != JsonValueKind.Null)
        {
            if (watchEl.ValueKind != JsonValueKind.Array)
            {
                return HostingError.Invalid($"{AppDevConfig.FileName}.watch must be an array of glob patterns.");
            }

            var index = 0;
            foreach (var item in watchEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    return HostingError.Invalid($"{AppDevConfig.FileName}.watch[{index}] must be a non-empty glob string.");
                }

                watch.Add(item.GetString()!);
                index++;
            }
        }

        int? port = null;
        if (root.TryGetProperty("port", out var portEl) && portEl.ValueKind != JsonValueKind.Null)
        {
            if (portEl.ValueKind != JsonValueKind.Number || !portEl.TryGetInt32(out var parsedPort) || parsedPort is < 1 or > 65535)
            {
                return HostingError.Invalid($"{AppDevConfig.FileName}.port must be an integer between 1 and 65535.");
            }

            port = parsedPort;
        }

        var sharedAssets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("sharedAssets", out var sharedEl) && sharedEl.ValueKind != JsonValueKind.Null)
        {
            if (sharedEl.ValueKind != JsonValueKind.Object)
            {
                return HostingError.Invalid($"{AppDevConfig.FileName}.sharedAssets must be an object mapping bundle names to local directories.");
            }

            foreach (var prop in sharedEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prop.Value.GetString()))
                {
                    return HostingError.Invalid($"{AppDevConfig.FileName}.sharedAssets.{prop.Name} must be a non-empty directory path.");
                }

                sharedAssets[prop.Name] = prop.Value.GetString()!;
            }
        }

        var collections = new List<string>();
        if (root.TryGetProperty("collections", out var names))
        {
            if (names.ValueKind != JsonValueKind.Array)
            {
                return HostingError.Invalid("collections must be an array of collection names for main.");
            }
            foreach (var name in names.EnumerateArray())
            {
                if (name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString()))
                {
                    return HostingError.Invalid("Each collection name must be a non-empty string.");
                }
                collections.Add(name.GetString()!);
            }
        }
        if (root.TryGetProperty("localCollection", out var collection))
        {
            if (collection.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(collection.GetString()))
            {
                return HostingError.Invalid("localCollection must be a collection name.");
            }
            collections.Add(collection.GetString()!);
        }
        var secrets = new List<string>();
        if (root.TryGetProperty("secrets", out var required))
        {
            if (required.ValueKind != JsonValueKind.Array)
            {
                return HostingError.Invalid("secrets must be an array of secret names.");
            }
            foreach (var item in required.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 64 } name
                    || char.IsAsciiDigit(name[0]) || !name.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_'))
                {
                    return HostingError.Invalid("Use 1 to 64 uppercase letters, digits or underscores. Start with a letter or underscore.");
                }
                secrets.Add(name);
            }
        }
        string? language = null;
        if (root.TryGetProperty("language", out var choice))
        {
            if (choice.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(choice.GetString()))
            {
                return HostingError.Invalid("language must be a language id.");
            }
            language = choice.GetString();
        }
        string? buildDirectory = null;
        if (root.TryGetProperty("buildDirectory", out var folder))
        {
            if (folder.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(folder.GetString()))
            {
                return HostingError.Invalid("buildDirectory must be an app folder.");
            }
            buildDirectory = folder.GetString();
        }
        string? previewData = null;
        if (root.TryGetProperty("previewData", out var data))
        {
            if (data.ValueKind != JsonValueKind.String || data.GetString() is not ("empty" or "copy" or "live"))
            {
                return HostingError.Invalid("Set previewData to empty, copy or live in terrascale.dev.json.");
            }
            previewData = data.GetString();
        }
        return new AppDevConfig(build, devBuild ?? build, watch, port, sharedAssets, collections, secrets, language, buildDirectory, previewData);
    }

    internal static async ValueTask<string?> TryReadManifestNameAsync(string directory, CancellationToken ct)
    {
        var manifestPath = Path.Combine(directory, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(manifestPath);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("name", out var nameEl)
                && nameEl.ValueKind == JsonValueKind.String)
            {
                return nameEl.GetString();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }

        return null;
    }

    internal static string ResolveSafePath(string root, string relativePath)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = rootFull + Path.DirectorySeparatorChar;
        if (!string.Equals(combined, rootFull, StringComparison.Ordinal)
            && !combined.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Path '{relativePath}' escapes the app directory.");
        }

        return combined;
    }
}
