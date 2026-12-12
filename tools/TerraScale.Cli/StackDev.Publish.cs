using System.ComponentModel;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal readonly union StackPublication(StackSpec, HostingError);

internal static partial class StackDev
{
    public static async Task<StackPublication> PublishAsync(
        StackSpec spec, StackBuild? build, string directory, string repository, string? platform, bool json, CancellationToken ct)
    {
        var host = repository.Split('/')[0];
        if (repository.Length is 0 or > 248 || !repository.Contains('/')
            || !host.Contains('.') && !host.Contains(':') && host != "localhost"
            || repository.Contains('@') || repository.AsSpan(host.Length).Contains(':')
            || !Uri.TryCreate($"https://{host}", UriKind.Absolute, out var origin) || origin.Port == 0
            || StackRules.Check(WithImage(spec, repository), false) is not null)
        {
            return HostingError.Invalid("Supply a fully qualified registry repository without a tag or digest, for example registry.example.org/team/app.");
        }
        if (platform is not null && !ValidPlatforms(platform))
        {
            return HostingError.Invalid("Choose linux/amd64, linux/arm64 or both separated by a comma.");
        }
        if (!TryResolveBuild(directory, build, publish: true, out var resolvedBuild, out var buildError))
        {
            return HostingError.Invalid(buildError!);
        }

        var web = spec.Services.Single(s => s.Port is not null);
        if (spec.Services.Any(s => s != web && !s.Image.Contains("@sha256:", StringComparison.Ordinal)))
        {
            return HostingError.Invalid("Pin every sidecar image by SHA-256 digest before publishing the web service.");
        }

        var tag = $"{repository}:ts-{Guid.NewGuid():N}";
        DirectoryInfo? metadata = null;
        try
        {
            metadata = Directory.CreateTempSubdirectory("ts-release-");
            var path = Path.Combine(metadata.FullName, "result.json");
            List<string> arguments = ["buildx", "build", "--metadata-file", path, "--file", resolvedBuild.Dockerfile, "--tag", tag, "--push"];
            if (platform is not null)
            {
                arguments.AddRange(["--platform", platform]);
            }
            arguments.Add(resolvedBuild.Context);
            if (!json)
            {
                Console.WriteLine($"Publishing {web.Name} to {tag}…");
            }
            var built = await DockerAsync(directory, null, [.. arguments], ct, quiet: json);
            if (!built.Succeeded)
            {
                var detail = built.Diagnostic is { } text ? $"\n{(text.Length > 2048 ? text[^2048..] : text)}" : "";
                return HostingError.Invalid($"Docker Buildx could not publish the image. Check the build, platform and registry login.{detail}");
            }

            await using var file = File.OpenRead(path);
            using var result = await JsonDocument.ParseAsync(file, cancellationToken: ct);
            if (result.RootElement.ValueKind != JsonValueKind.Object
                || !result.RootElement.TryGetProperty("containerimage.digest", out var digest)
                || digest.ValueKind != JsonValueKind.String || digest.GetString() is not { } value
                || !value.StartsWith("sha256:", StringComparison.Ordinal) || !StackRules.ValidVersion(value[7..]))
            {
                return HostingError.Invalid("Buildx returned no image digest. The deployment was skipped.");
            }

            var published = $"{repository}@{value}";
            var manifest = WithImage(spec, published);
            if (StackRules.Check(manifest, true) is { } issue)
            {
                return HostingError.Invalid(issue);
            }
            if (!json)
            {
                Console.WriteLine($"Deploying {published}");
            }
            return manifest;
        }
        catch (Win32Exception)
        {
            return HostingError.Invalid("Install Docker with Buildx and check the daemon.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return HostingError.Invalid("The CLI could not read the published digest. Check the registry before retrying.");
        }
        finally
        {
            try
            {
                metadata?.Delete(true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool ValidPlatforms(string platform)
    {
        var targets = platform.Split(',');
        return targets.Length is 1 or 2 && targets.All(item => item is "linux/amd64" or "linux/arm64")
            && targets.Distinct(StringComparer.Ordinal).Count() == targets.Length;
    }

    private static StackSpec WithImage(StackSpec spec, string image) => spec with
    {
        Services = [.. spec.Services.Select(s => s.Port is null ? s : s with { Image = image })],
    };
}
