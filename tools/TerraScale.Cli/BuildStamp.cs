using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal sealed record BuildStamp(int Format, string Cli, string Sdk, string Toolchain, string Sources, string Component, long Bytes, DateTimeOffset BuiltAt)
{
    internal const int CurrentFormat = 1;

    internal bool Matches(string toolchain, string sources) =>
        Format == CurrentFormat && Cli == CliInfo.Version && Sdk == CliInfo.Sdk && Toolchain == toolchain && Sources == sources;
}

internal sealed record AppBuildOutput(byte[] Component, BuildStamp? Stamp, bool Cached);

internal readonly union AppBuildResult(AppBuildOutput, HostingError);

internal sealed record StampedComponent(byte[] Component, BuildStamp Stamp);

internal sealed record MissingStamp;

internal readonly union StampedResult(StampedComponent, MissingStamp, HostingError);

internal sealed record SdkStatus(IReadOnlyList<string> Missing, IReadOnlyList<string> Changed)
{
    internal bool Current => Missing.Count == 0 && Changed.Count == 0;

    internal string Describe() => string.Join(", ", Missing.Select(file => file + " (missing)").Concat(Changed));
}

internal static class CliInfo
{
    private const string SdkPrefix = "Sdk.";

    internal static string Version { get; } =
        typeof(CliInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(CliInfo).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    internal static IReadOnlyList<string> SdkFiles { get; } = typeof(CliInfo).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith(SdkPrefix, StringComparison.Ordinal))
        .Select(name => name[SdkPrefix.Length..])
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static readonly Lazy<string> SdkDigest = new(() =>
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in SdkFiles)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(file));
            hash.AppendData([0]);
            hash.AppendData(SHA256.HashData(Normalize(ReadSdkFile(file))));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    });

    internal static string Sdk => SdkDigest.Value;

    internal static string ReadSdkFile(string file) => ReadResource(SdkPrefix + file);

    internal static string ReadResource(string resource)
    {
        using var stream = typeof(CliInfo).Assembly.GetManifestResourceStream(resource)
            ?? throw new IOException($"Missing template '{resource}'. Reinstall the TerraScale CLI.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static async Task<SdkStatus> CheckSdkAsync(string directory, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetFullPath(directory), "TerraScale");
        var missing = new List<string>();
        var changed = new List<string>();
        foreach (var file in SdkFiles)
        {
            var path = Path.Combine(folder, file);
            if (!File.Exists(path))
            {
                missing.Add(file);
            }
            else if (!Normalize(await File.ReadAllTextAsync(path, ct)).AsSpan().SequenceEqual(Normalize(ReadSdkFile(file))))
            {
                changed.Add(file);
            }
        }

        return new SdkStatus(missing, changed);
    }

    private static byte[] Normalize(string text) => Encoding.UTF8.GetBytes(text.TrimStart('﻿').ReplaceLineEndings("\n"));
}

internal readonly record struct PreviewCheckResult(bool Ready, string Message);

internal static class BuildStore
{
    private const string ComponentFile = "app.wasm";
    private const string StampFile = "build.json";

    internal static string CacheDirectory(string root) => Path.Combine(Path.GetFullPath(root), "obj", "terrascale", "last");

    internal static string PreviewDirectory(string root) => Path.Combine(Path.GetFullPath(root), "bin", "preview");

    internal static async Task<PreviewCheckResult> VerifyPreviewAsync(string directory, BuildStamp stamp, SdkStatus? sdkStatus, CancellationToken ct)
    {
        if (stamp.Sdk != CliInfo.Sdk)
        {
            return new PreviewCheckResult(false, "The app SDK changed since the preview. Run ts dev again.");
        }
        if (stamp.Cli != CliInfo.Version)
        {
            return new PreviewCheckResult(false, $"The preview was built by ts {stamp.Cli}, but this is ts {CliInfo.Version}. Run ts dev again.");
        }

        var sdk = sdkStatus ?? await CliInfo.CheckSdkAsync(directory, ct);
        if (!sdk.Current)
        {
            return new PreviewCheckResult(false, $"TerraScale/ does not match the app SDK bundled with ts {CliInfo.Version}: {sdk.Describe()}. Run ts sdk update, then ts dev.");
        }

        if (await AppSources.FingerprintAsync(directory, ct) != stamp.Sources)
        {
            return new PreviewCheckResult(false, "Sources changed since the last ts dev build. Wait for ts dev to finish rebuilding or run ts deploy.");
        }

        return new PreviewCheckResult(true, $"ready for ts deploy --preview, built {stamp.BuiltAt:u}");
    }

    internal static async Task WriteAsync(string directory, byte[] component, BuildStamp stamp, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var json = Path.Combine(directory, StampFile);
        File.Delete(json);
        await AppBuild.SaveAsync(Path.Combine(directory, ComponentFile), component, ct);
        await AppBuild.SaveAsync(json, JsonSerializer.SerializeToUtf8Bytes(stamp, HostingJson.Options), ct);
    }

    internal static async Task<StampedResult> ReadAsync(string directory, CancellationToken ct)
    {
        var json = Path.Combine(directory, StampFile);
        var file = Path.Combine(directory, ComponentFile);
        if (!File.Exists(json) || !File.Exists(file))
        {
            return new MissingStamp();
        }

        BuildStamp? stamp;
        try
        {
            stamp = JsonSerializer.Deserialize<BuildStamp>(await File.ReadAllBytesAsync(json, ct), HostingJson.Options);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            return new MissingStamp();
        }

        if (stamp is null || stamp.Format != BuildStamp.CurrentFormat)
        {
            return new MissingStamp();
        }

        return await AppBuild.ReadAsync(file, ct) switch
        {
            byte[] bytes when bytes.LongLength == stamp.Bytes && AppBundles.Digest(bytes) == stamp.Component => new StampedComponent(bytes, stamp),
            byte[] => HostingError.Invalid($"{file} does not match its build record."),
            HostingError error => error,
        };
    }
}
