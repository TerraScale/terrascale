using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using TerraScale.Dashboard.Pages.Functions.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Functions.ViewModels;

internal static partial class FunctionsViewModel
{
    private const long MaxManifestBytes = 256 * 1024;
    private const long MaxBuildBytes = 30L * 1024 * 1024;
    private static readonly TimeSpan ReadyPoll = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReadyWait = TimeSpan.FromSeconds(30);

    internal static async ValueTask<ConsoleCommandOutcome> DeployAsync(
        TerraScaleClient client, TimeProvider clock, string projectId, DashboardForm form, IFormFileCollection files, CancellationToken cancellationToken)
    {
        if (Target(form) is not { } target)
        {
            return Refresh;
        }

        if (files.GetFile("manifest") is not { Length: > 0 and <= MaxManifestBytes } manifestFile)
        {
            return new ConsoleInvalid("Build before deploying", "The build did not produce a manifest. Build again and deploy.");
        }

        var sources = new List<FunctionSourceEntry>();
        foreach (var file in files.GetFiles("source"))
        {
            sources.Add(new FunctionSourceEntry(file.FileName, await ReadTextAsync(file, cancellationToken)));
        }

        if (Roles(form.Raw("roles")) is not { } roles)
        {
            return new ConsoleInvalid("Build before deploying", "The build outputs are incomplete. Build again and deploy.");
        }

        var build = new List<FunctionUploadPart>();
        long buildBytes = 0;
        foreach (var file in files.GetFiles("build"))
        {
            buildBytes += file.Length;
            if (buildBytes > MaxBuildBytes || !roles.TryGetValue(file.FileName, out var role))
            {
                return new ConsoleInvalid("Build before deploying", "The build outputs are incomplete or too large. Build again and deploy.");
            }

            build.Add(new FunctionUploadPart(file.FileName, role, await ReadBytesAsync(file, cancellationToken), file.ContentType is { Length: > 0 } type ? type : "application/octet-stream"));
        }

        if (!build.Any(static part => part.Role == FunctionPartRole.Module))
        {
            return new ConsoleInvalid("Build before deploying", "The build has no module. Build again and deploy.");
        }

        var manifest = await ReadBytesAsync(manifestFile, cancellationToken);
        var message = form["message"] is { Length: > 0 } text ? text.Trim() : null;
        var deploy = new DeployRequest(projectId, target.Function, target.Environment, form["activate"] == "true");
        return FunctionSourceArchive.Pack(sources) switch
        {
            FunctionSourceArchiveInvalid invalid => new ConsoleInvalid("Check the source files", invalid.Message),
            FunctionSourceArchive packed => await UploadAsync(client, clock, deploy, new FunctionVersionUpload(manifest, build, packed.Bytes, message), cancellationToken),
        };
    }

    private sealed record DeployRequest(string ProjectId, string Function, string Environment, bool Activate);

    private static async ValueTask<ConsoleCommandOutcome> UploadAsync(
        TerraScaleClient client, TimeProvider clock, DeployRequest deploy, FunctionVersionUpload upload, CancellationToken cancellationToken) =>
        await client.Functions.UploadVersionAsync(deploy.ProjectId, deploy.Function, upload, cancellationToken) switch
        {
            FunctionVersionDetail version => await ActivateWhenReadyAsync(client, clock, deploy, version, cancellationToken),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    private static async ValueTask<ConsoleCommandOutcome> ActivateWhenReadyAsync(
        TerraScaleClient client, TimeProvider clock, DeployRequest deploy, FunctionVersionDetail version, CancellationToken cancellationToken)
    {
        var versionUrl = FunctionsRoutes.FunctionUrl(deploy.ProjectId, deploy.Function, FunctionsView.Versions, deploy.Environment, (FunctionsRoutes.VersionQuery, version.Id));
        var settled = await WaitUntilSettledAsync(client, clock, deploy.ProjectId, deploy.Function, version, cancellationToken);
        if (settled.State != FunctionVersionState.Ready)
        {
            return new ConsoleRedirected(versionUrl);
        }

        if (!deploy.Activate)
        {
            return new ConsoleRedirected(FunctionsRoutes.FunctionUrl(deploy.ProjectId, deploy.Function, FunctionsView.Test, deploy.Environment, (FunctionsRoutes.VersionQuery, settled.Id)));
        }

        return await client.Functions.ActivateAsync(deploy.ProjectId, deploy.Function, new ActivateFunctionVersionRequest(settled.Id), deploy.Environment, cancellationToken) switch
        {
            FunctionEnvironmentState => new ConsoleRedirected(FunctionsRoutes.FunctionUrl(deploy.ProjectId, deploy.Function, FunctionsView.Overview, deploy.Environment)),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static async ValueTask<FunctionVersionDetail> WaitUntilSettledAsync(
        TerraScaleClient client, TimeProvider clock, string projectId, string function, FunctionVersionDetail version, CancellationToken cancellationToken)
    {
        var deadline = clock.GetUtcNow() + ReadyWait;
        var current = version;
        while (current.State == FunctionVersionState.Preparing && clock.GetUtcNow() < deadline)
        {
            await Task.Delay(ReadyPoll, clock, cancellationToken);
            current = await client.Functions.GetVersionAsync(projectId, function, version.Id, cancellationToken) switch
            {
                FunctionVersionDetail detail => detail,
                ApiFailure => current,
            };
        }

        return current;
    }

    private static Dictionary<string, FunctionPartRole>? Roles(string json)
    {
        if (json.Length is 0 or > 16 * 1024)
        {
            return null;
        }

        Dictionary<string, string>? raw;
        try
        {
            raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json, DashboardJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }

        var roles = new Dictionary<string, FunctionPartRole>(StringComparer.Ordinal);
        foreach (var (name, value) in raw ?? [])
        {
            FunctionPartRole? role = value switch
            {
                "module" => FunctionPartRole.Module,
                "dependency" => FunctionPartRole.Dependency,
                "linemap" => FunctionPartRole.LineMap,
                "build_log" => FunctionPartRole.BuildLog,
                "other" => FunctionPartRole.Other,
                _ => null,
            };
            if (role is not { } known || FunctionSourceArchive.PathProblem(name) is not null)
            {
                return null;
            }

            roles[name] = known;
        }

        return roles;
    }

    private static async ValueTask<string> ReadTextAsync(IFormFile file, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static async ValueTask<ReadOnlyMemory<byte>> ReadBytesAsync(IFormFile file, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream((int)file.Length);
        await file.CopyToAsync(stream, cancellationToken);
        return stream.ToArray();
    }
}
