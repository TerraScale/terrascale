using System.Diagnostics;
using TerraScale;
using HostingOrigins = TerraScale.Hosting.AppOrigins;

namespace TerraScale.Cli.Apps;

internal static class AppPlatformCommands
{
    internal static async Task<int> PinAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string tenantId,
        string version,
        bool json,
        CancellationToken ct)
    {
        if (!HostingOrigins.IsValidVersion(version))
        {
            return AppCliOutput.WriteError("Version must be a 64-character lowercase SHA-256.", json, "invalid_arguments", exitCode: AppExitCodes.Usage);
        }

        return await apps.SetPinAsync(projectId, appName, tenantId, version, reason: null, ct).ConfigureAwait(false) switch
        {
            AppPinInfo pin => json ? AppCliOutput.WriteJson(pin) : WritePin(pin, "Pinned"),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "pin", json),
        };
    }

    internal static async Task<int> UnpinAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string tenantId,
        bool json,
        CancellationToken ct)
    {
        return await apps.DeletePinAsync(projectId, appName, tenantId, ct).ConfigureAwait(false) switch
        {
            DeletedAppPinResponse deleted => json
                ? AppCliOutput.WriteJson(deleted)
                : WriteUnpinned(deleted),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "unpin", json),
        };
    }

    internal static async Task<int> ListPinsAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string? cursor,
        int? limit,
        bool json,
        CancellationToken ct)
    {
        return await apps.ListPinsAsync(projectId, appName, cursor, limit, ct).ConfigureAwait(false) switch
        {
            AppPinListResponse res => WritePinList(res, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "pins", json),
        };
    }

    private static int WritePinList(AppPinListResponse res, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(res);
        }

        if (res.Items.Count == 0)
        {
            Console.WriteLine($"No tenant pins for {AppAnsi.Bold(res.App)} (0/{res.MaxPins}).");
            return AppExitCodes.Ok;
        }

        Console.WriteLine($"{AppAnsi.Bold(res.App)}  ({res.PinnedCount}/{res.MaxPins} pins)");
        Console.WriteLine("TENANT\tNAME\tVERSION\tPINNED\tREASON");
        foreach (var p in res.Items)
        {
            var label = p.Name ?? p.ExternalId ?? "-";
            var reason = p.Reason ?? "-";
            Console.WriteLine($"{p.TenantId}\t{label}\t{AppCliOutput.ShortVersion(p.Version)}\t{p.PinnedAt:u}\t{reason}");
        }

        if (!string.IsNullOrEmpty(res.NextCursor))
        {
            Console.Error.WriteLine(AppAnsi.Dim($"more available; pass --cursor {res.NextCursor}", error: true));
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> GetPinAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string tenantId,
        bool json,
        CancellationToken ct)
    {
        return await apps.GetPinAsync(projectId, appName, tenantId, ct).ConfigureAwait(false) switch
        {
            AppPinInfo pin => json ? AppCliOutput.WriteJson(pin) : WritePin(pin, "Pin"),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "pins", json),
        };
    }

    private static int WritePin(AppPinInfo pin, string label)
    {
        Console.WriteLine($"{AppAnsi.Green(label)} {AppAnsi.Bold(pin.App)}  tenant {pin.TenantId}  ->  {AppCliOutput.ShortVersion(pin.Version)}");
        Console.WriteLine($"Version  {pin.Version}");
        Console.WriteLine($"Pinned   {pin.PinnedAt:u}  ({pin.PinnedCount}/{pin.MaxPins} pins)");
        return AppExitCodes.Ok;
    }

    private static int WriteUnpinned(DeletedAppPinResponse deleted)
    {
        Console.WriteLine($"Unpinned {AppAnsi.Bold(deleted.App)}  tenant {deleted.TenantId}  ({deleted.PinnedCount} remaining)");
        return AppExitCodes.Ok;
    }

    internal static async Task<int> RegistryAsync(
        AppsClient apps,
        string projectId,
        string? tenant,
        string? userId,
        bool json,
        CancellationToken ct)
    {
        return await apps.GetRegistryAsync(projectId, tenant, userId, ct).ConfigureAwait(false) switch
        {
            AppRegistryResponse res => WriteRegistry(res, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "registry", json),
        };
    }

    private static int WriteRegistry(AppRegistryResponse res, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(res);
        }

        if (res.Apps.Count == 0)
        {
            Console.WriteLine("No apps in registry.");
            return AppExitCodes.Ok;
        }

        Console.WriteLine("APP\tMOUNT\tVERSION\tMENU\tPERMS\tTOOLS");
        foreach (var app in res.Apps)
        {
            Console.WriteLine($"{app.App}\t{app.Mount}\t{AppCliOutput.ShortVersion(app.Version)}\t{app.Menu.Count}\t{app.Permissions.Count}\t{app.Tools.Count}");
        }

        Console.Error.WriteLine(AppAnsi.Dim(res.PermissionsNote, error: true));
        Console.Error.WriteLine(AppAnsi.Dim(res.TrustNote, error: true));
        return AppExitCodes.Ok;
    }

    internal static async Task<int> AssetsDeployAsync(
        AppsClient apps,
        string projectId,
        string bundle,
        string folder,
        string? expectedVersion,
        bool createOnly,
        bool json,
        CancellationToken ct)
    {
        if (!HostingOrigins.IsValidName(bundle))
        {
            return AppCliOutput.WriteError("Bundle name must be 1 to 32 lowercase ASCII letters, digits or hyphens.", json, "invalid_asset_bundle", exitCode: AppExitCodes.Usage);
        }

        var started = Stopwatch.GetTimestamp();
        var walkStarted = Stopwatch.GetTimestamp();
        var walkResult = await AppAssetWalker.WalkAsync(
            Path.GetFullPath(folder),
            new TerraScale.Hosting.AppAssetsBinding(".", "/"),
            ct).ConfigureAwait(false);
        if (walkResult is TerraScale.Hosting.HostingError walkError)
        {
            return AppCliOutput.WriteHostingError(walkError, json);
        }

        var walked = walkResult switch
        {
            IReadOnlyList<LocalAppAsset> list => list,
            TerraScale.Hosting.HostingError => [],
        };
        var walkMs = Stopwatch.GetElapsedTime(walkStarted).TotalMilliseconds;

        var byDigest = new Dictionary<string, LocalAppAsset>(StringComparer.Ordinal);
        var entries = new List<AppAssetEntry>(walked.Count);
        foreach (var asset in walked)
        {
            entries.Add(asset.Entry);
            byDigest.TryAdd(asset.Entry.Sha256, asset);
        }

        var checkStarted = Stopwatch.GetTimestamp();
        var digests = byDigest.Keys.ToArray();
        var missingList = new List<string>();
        if (digests.Length > 0)
        {
            var missingOutcome = await apps.MissingAssetBundleBlobsAsync(projectId, bundle, digests, ct).ConfigureAwait(false);
            if (missingOutcome is ApiFailure missingFail)
            {
                return AppCliOutput.WriteApiFailure(missingFail, "assets deploy", json);
            }

            var missingRes = missingOutcome switch
            {
                MissingBlobsResponse r => r,
                ApiFailure => throw new InvalidOperationException(),
            };
            missingList.AddRange(missingRes.Missing);
        }

        var checkMs = Stopwatch.GetElapsedTime(checkStarted).TotalMilliseconds;

        var uploadStarted = Stopwatch.GetTimestamp();
        var blobsUploaded = 0;
        long bytesUploaded = 0;
        foreach (var digest in missingList)
        {
            if (!byDigest.TryGetValue(digest, out var asset))
            {
                continue;
            }

            await using var stream = new FileStream(asset.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            var uploadOutcome = await apps.UploadAssetBundleBlobAsync(
                projectId,
                bundle,
                digest,
                stream,
                decodedBytes: asset.Entry.Bytes,
                compress: AppAssetWalker.IsCompressible(asset.Entry.ContentType),
                progress: null,
                ct).ConfigureAwait(false);
            if (uploadOutcome is ApiFailure uploadFail)
            {
                return AppCliOutput.WriteApiFailure(uploadFail, "assets deploy", json);
            }

            blobsUploaded++;
            bytesUploaded += asset.Entry.Bytes;
        }

        var uploadMs = Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds;
        var blobsTotal = byDigest.Count;

        var activateStarted = Stopwatch.GetTimestamp();
        var outcome = await apps.CreateAssetBundleVersionAsync(
            projectId,
            bundle,
            new CreateSharedAssetVersionRequest(entries, expectedVersion, createOnly),
            ct).ConfigureAwait(false);
        var activateMs = Stopwatch.GetElapsedTime(activateStarted).TotalMilliseconds;
        var totalMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return outcome switch
        {
            SharedAssetBundleInfo info => json
                ? AppCliOutput.WriteJson(new { bundle = info, blobsTotal, blobsUploaded, bytesUploaded, timingsMs = new { assetsMs = walkMs, checkMs, uploadMs, activateMs, totalMs } })
                : WriteAssetBundleDeployed(info, blobsUploaded, blobsTotal, bytesUploaded, walkMs, checkMs, uploadMs, activateMs, totalMs),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "assets deploy", json),
        };
    }

    private static int WriteAssetBundleDeployed(
        SharedAssetBundleInfo info,
        int uploaded,
        int total,
        long bytes,
        double assetsMs,
        double checkMs,
        double uploadMs,
        double activateMs,
        double totalMs)
    {
        Console.WriteLine($"{AppAnsi.Green("Deployed")} bundle {AppAnsi.Bold(info.Name)}  {AppAnsi.Dim(info.ShortVersion)}");
        Console.WriteLine($"Version  {info.Version}");
        var active = info.Versions.Count > 0 ? info.Versions[0] : null;
        if (active is not null)
        {
            Console.WriteLine($"Assets   {active.AssetCount} files ({AppCliOutput.FormatBytes(active.AssetBytes)})  {uploaded}/{total} uploaded ({AppCliOutput.FormatBytes(bytes)})");
        }

        Console.WriteLine($"Timing   {AppAnsi.Dim($"assets {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(assetsMs))}  check {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(checkMs))}  upload {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(uploadMs))}  activate {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(activateMs))}  total {AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(totalMs))}")}");
        return AppExitCodes.Ok;
    }

    internal static async Task<int> AssetsListBundlesAsync(AppsClient apps, string projectId, bool json, CancellationToken ct)
    {
        return await apps.ListAssetBundlesAsync(projectId, ct).ConfigureAwait(false) switch
        {
            SharedAssetBundleList list => WriteBundleList(list, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "assets list", json),
        };
    }

    private static int WriteBundleList(SharedAssetBundleList list, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(list);
        }

        if (list.Items.Count == 0)
        {
            Console.WriteLine("No shared asset bundles deployed.");
            return AppExitCodes.Ok;
        }

        Console.WriteLine("BUNDLE\tVERSION\tVERSIONS\tMOUNTED BY\tUPDATED");
        foreach (var b in list.Items)
        {
            var mounted = b.MountedBy.Count == 0 ? "-" : string.Join(',', b.MountedBy);
            Console.WriteLine($"{b.Name}\t{b.ShortVersion}\t{b.Versions.Count}\t{mounted}\t{b.UpdatedAt:u}");
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> AssetsListFilesAsync(
        AppsClient apps,
        string projectId,
        string bundle,
        string? version,
        string? prefix,
        int limit,
        bool json,
        CancellationToken ct)
    {
        return await apps.ListAssetBundleAssetsAsync(projectId, bundle, version, prefix, limit, cursor: null, ct).ConfigureAwait(false) switch
        {
            SharedAssetListResponse res => WriteBundleFiles(res, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "assets list", json),
        };
    }

    private static int WriteBundleFiles(SharedAssetListResponse res, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(res);
        }

        Console.WriteLine($"{AppAnsi.Bold(res.Bundle)}  {AppAnsi.Dim(res.ShortVersion)}  ({res.Total} files)");
        foreach (var item in res.Items)
        {
            Console.WriteLine($"{item.Path}\t{AppCliOutput.FormatBytes(item.Bytes)}\t{item.ContentType}\t{AppCliOutput.ShortVersion(item.Sha256)}");
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> AssetsRollbackAsync(
        AppsClient apps,
        string projectId,
        string bundle,
        string? version,
        string? expectedVersion,
        bool json,
        CancellationToken ct)
    {
        var req = new RollbackSharedAssetBundleRequest(version, expectedVersion);
        return await apps.RollbackAssetBundleAsync(projectId, bundle, req, ct).ConfigureAwait(false) switch
        {
            SharedAssetBundleInfo info => json
                ? AppCliOutput.WriteJson(info)
                : WriteAssetBundleRolledBack(info),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "assets rollback", json),
        };
    }

    private static int WriteAssetBundleRolledBack(SharedAssetBundleInfo info)
    {
        Console.WriteLine($"{AppAnsi.Green("Rolled back")} bundle {AppAnsi.Bold(info.Name)}  {AppAnsi.Dim(info.ShortVersion)}");
        Console.WriteLine($"Version  {info.Version}");
        return AppExitCodes.Ok;
    }

    internal static async Task<int> IssuesListAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string? status,
        int limit,
        string? tenantId,
        bool json,
        CancellationToken ct)
    {
        var filter = new AppErrorIssueListFilter(Status: status, Limit: limit, TenantId: tenantId);
        return await apps.ListIssuesAsync(projectId, appName, filter, ct).ConfigureAwait(false) switch
        {
            AppErrorIssueListResponse res => WriteIssuesList(res, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "issues", json),
        };
    }

    private static int WriteIssuesList(AppErrorIssueListResponse res, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(res);
        }

        if (res.Items.Count == 0)
        {
            Console.WriteLine("No issues found.");
            return AppExitCodes.Ok;
        }

        Console.WriteLine("ID\tSTATUS\tLEVEL\tCOUNT\tLAST SEEN\tTITLE");
        foreach (var issue in res.Items)
        {
            var status = issue.Status switch
            {
                "open" => AppAnsi.Red(issue.Status),
                "resolved" => AppAnsi.Green(issue.Status),
                "ignored" => AppAnsi.Dim(issue.Status),
                _ => issue.Status,
            };
            Console.WriteLine($"{issue.IssueId}\t{status}\t{issue.Level}\t{issue.Count}\t{issue.LastSeen:u}\t{issue.Title}");
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> IssueShowAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string issueId,
        bool json,
        CancellationToken ct)
    {
        return await apps.GetIssueAsync(projectId, appName, issueId, limit: 10, range: "30d", ct).ConfigureAwait(false) switch
        {
            AppErrorIssueDetailResponse res => WriteIssueDetail(res, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "issues show", json),
        };
    }

    private static int WriteIssueDetail(AppErrorIssueDetailResponse res, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(res);
        }

        var issue = res.Issue;
        Console.WriteLine($"{AppAnsi.Bold(issue.Type)}: {issue.Title}");
        Console.WriteLine($"ID       {issue.IssueId}  status {issue.Status}  level {issue.Level}  count {issue.Count}");
        Console.WriteLine($"Seen     first {issue.FirstSeen:u} ({AppCliOutput.ShortVersion(issue.FirstRelease)})  last {issue.LastSeen:u} ({AppCliOutput.ShortVersion(issue.LastRelease)})");
        if (issue.Culprit is not null)
        {
            Console.WriteLine($"Culprit  {issue.Culprit}");
        }

        if (res.Events.Count > 0)
        {
            var latest = res.Events[0];
            Console.WriteLine($"Latest   {latest.OccurredAt:u}  {latest.Method} {latest.RoutePath}  status {latest.Status}  release {AppCliOutput.ShortVersion(latest.Release)}");
            if (latest.Frames.Count > 0)
            {
                Console.WriteLine("Stack");
                foreach (var frame in latest.Frames)
                {
                    var loc = frame.File is not null
                        ? $"{frame.File}{(frame.Line is { } l ? $":{l}" : "")}{(frame.Column is { } c ? $":{c}" : "")}"
                        : frame.Raw;
                    var fn = frame.Function is not null ? $"{frame.Function} " : "";
                    var prefix = frame.InApp ? "  > " : "    ";
                    Console.WriteLine($"{prefix}{fn}{loc}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(latest.Stack))
            {
                Console.WriteLine("Stack");
                Console.WriteLine(latest.Stack);
            }
        }

        return AppExitCodes.Ok;
    }
}
