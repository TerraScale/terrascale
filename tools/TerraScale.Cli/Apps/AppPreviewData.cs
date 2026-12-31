using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale;

namespace TerraScale.Cli.Apps;

internal static partial class AppDeployCommand
{
    private sealed record PreviewChoice(string? Key, string Data);
    private readonly union PreviewChoiceResult(PreviewChoice, AppDeployFailure);

    private static async ValueTask<PreviewChoiceResult> PreparePreviewAsync(AppsClient apps, string projectId,
        PreparedAppUpload prepared, JsonElement manifest, string? key, string? data, bool refresh, bool overrides, bool json, CancellationToken ct)
    {
        if (overrides)
        {
            if (key is not null || refresh || data is not null)
            {
                return new AppDeployFailure("Use --db without --key, --data or --refresh-data.", "invalid_arguments", AppExitCodes.Usage);
            }
            return new PreviewChoice(null, "live");
        }
        data ??= prepared.Project.DevConfig.PreviewData;
        if (data is null && Program.Interactive(json))
        {
            Console.Error.WriteLine("Empty starts with the production structure and no documents.");
            Console.Error.WriteLine("Copy starts with a private copy of production documents.");
            Console.Error.WriteLine("Live reads and writes production data directly.");
            Console.Error.Write("Which data should previews use? [empty/copy/live] (empty) ");
            data = (await Console.In.ReadLineAsync(ct))?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(data))
            {
                data = "empty";
            }
            if (data is "copy" or "live" or "empty")
            {
                var file = Path.Combine(prepared.Project.Directory, AppDevConfig.FileName);
                var config = File.Exists(file) ? JsonNode.Parse(await File.ReadAllTextAsync(file, ct))!.AsObject() : new JsonObject();
                config["previewData"] = data;
                var temporary = file + "." + Guid.NewGuid().ToString("N");
                try
                {
                    await File.WriteAllTextAsync(temporary, config.ToJsonString(new JsonSerializerOptions(Program.CompactJson) { WriteIndented = true }) + Environment.NewLine, ct);
                    File.Move(temporary, file, true);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
        }
        data ??= "empty";
        if (data is not ("copy" or "empty" or "live") || (key is not null && !TerraScale.Hosting.AppPreviewAddress.ValidKey(key)))
        {
            return new AppDeployFailure("Choose empty, copy or live and a key of 1 to 40 lowercase letters, digits or hyphens.", "invalid_arguments", AppExitCodes.Usage);
        }
        if (key is null && data == "live")
        {
            return new PreviewChoice(null, data);
        }
        key ??= "preview-" + Guid.NewGuid().ToString("N");
        var time = TimeProvider.System;
        var started = time.GetTimestamp();
        while (time.GetElapsedTime(started) < TimeSpan.FromMinutes(20))
        {
            var result = await apps.PreparePreviewDataAsync(projectId, prepared.AppName, new PreviewDataRequest(key, manifest, data, refresh), ct);
            refresh = false;
            if (result is ApiFailure failure)
            {
                if (failure.Code == "fork_too_large")
                {
                    if (Program.Interactive(json))
                    {
                        Console.Error.Write("The copy is too large. Start with empty databases instead? [y/N] ");
                        if ((await Console.In.ReadLineAsync(ct))?.Trim().ToLowerInvariant() is "y" or "yes")
                        {
                            data = "empty";
                            refresh = true;
                            continue;
                        }
                    }
                    return new AppDeployFailure("The copy is too large. Run ts preview --data empty.", failure.Code, AppExitCodes.Usage);
                }
                return FromApiFailure(failure, "preview");
            }
            var progress = result switch
            {
                PreviewDataResponse response => response,
                ApiFailure => throw new InvalidOperationException(),
            };
            if (progress.State == "ready")
            {
                return new PreviewChoice(key, data);
            }
            if (progress.State == "failed")
            {
                return new AppDeployFailure(progress.Error ?? "The copy failed. Run ts preview --refresh-data.", "copy_failed", AppExitCodes.Usage);
            }
            Console.Error.WriteLine(progress.Reason == "waiting" ? "Waiting for another copy to finish" :
                $"Copying preview data  {progress.Databases.Sum(d => d.DocumentsCopied)}/{progress.Databases.Sum(d => d.DocumentsTotal)} documents");
            await Task.Delay(TimeSpan.FromSeconds(2), time, ct);
        }
        return new AppDeployFailure($"The copy took over 20 minutes. Retry ts preview --key {key}.", "copy_timeout", AppExitCodes.Usage);
    }
}
