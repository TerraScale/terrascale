using System.Diagnostics;

namespace TerraScale.Cli.Apps;

internal static partial class AppDeployCommand
{
    private static async Task<AppDeployInfo> DeployInfoAsync(PreparedAppUpload upload, CancellationToken ct)
    {
        async Task<string?> GitAsync(string command)
        {
            var result = await AppBuildRunner.RunAsync(upload.Project.Directory, command, false, ct);
            return result.ExitCode == 0 ? result.Output : null;
        }
        var commit = Environment.GetEnvironmentVariable("GITHUB_SHA") ?? await GitAsync("git rev-parse --verify HEAD");
        var branch = Environment.GetEnvironmentVariable("GITHUB_HEAD_REF");
        if (string.IsNullOrEmpty(branch))
        {
            branch = Environment.GetEnvironmentVariable("GITHUB_REF_NAME") ?? await GitAsync("git symbolic-ref --quiet --short HEAD");
        }
        if (commit is not { Length: >= 7 and <= 64 } || !commit.All(char.IsAsciiHexDigit))
        {
            commit = null;
        }
        if (branch is not { Length: > 0 and <= 255 } || branch.Any(char.IsControl) || branch.Contains(':'))
        {
            branch = null;
        }
        return new AppDeployInfo((long)upload.BuildMs, (long)upload.UploadMs,
            (long)Stopwatch.GetElapsedTime(upload.TotalStarted).TotalMilliseconds, upload.BuildCached, commit, branch);
    }

    private static async Task<AppDeployFailure?> CheckReleaseAsync(AppsClient apps, HostedReleaseAppInfo deployed,
        string? previous, CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(5),
        };
        var url = new Uri(deployed.Url);
        var local = url.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) && url.Scheme == "http";
        var target = local ? new UriBuilder(url) { Host = "127.0.0.1" }.Uri : url;
        var errors = new List<string>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt != 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), TimeProvider.System, ct);
            }
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                if (local)
                {
                    request.Headers.Host = url.Authority;
                }
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)response.StatusCode < 500)
                {
                    return null;
                }
                errors.Add($"GET / returned HTTP {(int)response.StatusCode}.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                errors.Add("GET / timed out.");
            }
            catch (HttpRequestException ex)
            {
                errors.Add($"GET / failed ({ex.HttpRequestError}).");
            }
        }
        var message = "Release check failed. No earlier version to restore.";
        if (!string.IsNullOrEmpty(previous) && previous != deployed.Version)
        {
            var rollback = new RollbackAppRequest(previous, deployed.Version);
            message = await apps.RollbackAsync(deployed.ProjectId, deployed.Name, rollback, ct) switch
            {
                HostedReleaseAppInfo restored => $"Release check failed. Rolled back to {AppCliOutput.ShortVersion(restored.Version)}.",
                ApiFailure failure when failure is Conflict => "Release changed during the check. Skipped rollback.",
                ApiFailure failure => $"Rollback failed ({failure.Code}). Run ts status {deployed.Name}.",
            };
        }
        var filter = new AppLogFilter { Level = AppLogLevel.Error, Limit = 20 };
        if (await apps.GetLogsAsync(deployed.ProjectId, deployed.Name, filter, ct) is AppLogsResponse logs)
        {
            foreach (var item in logs.Items.OrderBy(item => item switch
            {
                AppGuestLogEntry guest => guest.At,
                AppRequestLogEntry request => request.At,
            }))
            {
                switch (item)
                {
                    case AppGuestLogEntry guest when guest.Version == deployed.Version:
                        errors.Add(new string(guest.Message.Take(300).Where(c => !char.IsControl(c)).ToArray()));
                        break;
                    case AppRequestLogEntry request when request.Version == deployed.Version:
                        errors.Add($"HTTP {request.Status} {request.ErrorCode}");
                        break;
                }
            }
        }
        return new AppDeployFailure(message + "\n" + string.Join("\n", errors.Distinct().TakeLast(4)), "release_check_failed", AppExitCodes.Error);
    }
}
