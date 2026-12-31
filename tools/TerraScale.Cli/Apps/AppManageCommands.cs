using TerraScale;

namespace TerraScale.Cli.Apps;

internal static class AppManageCommands
{
    internal static async Task<int> ListAsync(AppsClient apps, string projectId, bool json, CancellationToken ct)
    {
        return await apps.ListAsync(projectId, ct).ConfigureAwait(false) switch
        {
            HostedReleaseAppList list => WriteList(list, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "list", json),
        };
    }

    private static int WriteList(HostedReleaseAppList list, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(list);
        }

        if (list.Items.Count == 0)
        {
            Console.WriteLine("No apps deployed.");
            return AppExitCodes.Ok;
        }

        Console.WriteLine("NAME\tVERSION\tURL\tUPDATED");
        foreach (var app in list.Items)
        {
            var flag = app.NeedsRedeploy ? " (needs redeploy)" : "";
            Console.WriteLine($"{app.Name}\t{AppCliOutput.ShortVersion(app.Version)}{flag}\t{app.Url}\t{app.UpdatedAt:u}");
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> StatusAsync(AppsClient apps, string projectId, string appName, bool json, CancellationToken ct)
    {
        return await apps.GetAsync(projectId, appName, ct).ConfigureAwait(false) switch
        {
            HostedReleaseAppInfo info => WriteStatus(info, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "status", json),
        };
    }

    private static int WriteStatus(HostedReleaseAppInfo app, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(app);
        }

        Console.WriteLine($"{AppAnsi.Bold(app.Name)}  {(app.NeedsRedeploy ? AppAnsi.Yellow("needs redeploy") : AppAnsi.Green("active"))}");
        Console.WriteLine($"URL      {AppAnsi.Cyan(app.Url)}");
        Console.WriteLine($"Active   {app.Version}");
        Console.WriteLine($"Updated  {app.UpdatedAt:u}");
        if (app.Releases.Count > 0)
        {
            Console.WriteLine("Releases");
            foreach (var r in app.Releases)
            {
                var marker = r.Version == app.Version ? AppAnsi.Green(" *") : "  ";
                var redeploy = r.NeedsRedeploy ? AppAnsi.Yellow(" needs-redeploy") : "";
                Console.WriteLine($"{marker} {AppCliOutput.ShortVersion(r.Version)}  {r.CreatedAt:u}  mod {AppCliOutput.FormatBytes(r.ModuleBytes)}  assets {r.AssetCount} ({AppCliOutput.FormatBytes(r.AssetBytes)}){redeploy}");
            }
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> RollbackAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string? version,
        string? expectedVersion,
        bool json,
        CancellationToken ct)
    {
        var req = new RollbackAppRequest(version, expectedVersion);
        return await apps.RollbackAsync(projectId, appName, req, ct).ConfigureAwait(false) switch
        {
            HostedReleaseAppInfo info => json
                ? AppCliOutput.WriteJson(info)
                : WriteRolledBack(info),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "rollback", json),
        };
    }

    private static int WriteRolledBack(HostedReleaseAppInfo info)
    {
        Console.WriteLine($"{AppAnsi.Green("Rolled back")} {AppAnsi.Bold(info.Name)}  {AppCliOutput.ShortVersion(info.Version)}");
        Console.WriteLine($"URL  {AppAnsi.Cyan(info.Url)}");
        return AppExitCodes.Ok;
    }

    internal static async Task<int> DeleteAsync(
        AppsClient apps,
        string projectId,
        string appName,
        bool json,
        CancellationToken ct)
    {
        return await apps.DeleteAsync(projectId, appName, ct).ConfigureAwait(false) switch
        {
            DeletedAppResponse deleted => json
                ? AppCliOutput.WriteJson(deleted)
                : WriteDeleted(deleted),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "delete", json),
        };
    }

    private static int WriteDeleted(DeletedAppResponse deleted)
    {
        Console.WriteLine($"Deleted {AppAnsi.Bold(deleted.Name)}  blobs:{deleted.BlobsDeleted}  secrets:{deleted.SecretsDeleted}  jobs:{deleted.JobsDeleted}  ticks:{deleted.TicksDeleted}  rooms:{deleted.RoomsClosed}");
        return AppExitCodes.Ok;
    }

    internal static async Task<int> RoutesListAsync(AppsClient apps, string projectId, string appName, bool json, CancellationToken ct)
    {
        return await apps.GetRoutesAsync(projectId, appName, ct).ConfigureAwait(false) switch
        {
            AppRoutesResponse routes => WriteRoutes(routes, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "routes", json),
        };
    }

    private static int WriteRoutes(AppRoutesResponse res, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(res);
        }

        Console.WriteLine($"Generated  {AppAnsi.Cyan(res.GeneratedUrl)}  ({AppCliOutput.ShortVersion(res.Version)})");
        if (res.Routes.Count == 0)
        {
            Console.WriteLine("No custom routes declared.");
            return AppExitCodes.Ok;
        }

        Console.WriteLine("HOST\tPATH\tTENANT\tSTATE\tSOURCE\tNOTE");
        foreach (var r in res.Routes)
        {
            var note = r.ConflictApp is not null
                ? $"conflict:{r.ConflictApp}"
                : r.Reason ?? (r.VerifiedAt is { } v ? $"verified {v:u}" : "");
            var state = r.State switch
            {
                "active" => AppAnsi.Green(r.State),
                "waiting_verification" => AppAnsi.Yellow(r.State),
                "overridden" => AppAnsi.Red(r.State),
                _ => r.State,
            };
            Console.WriteLine($"{r.Host}\t{r.Path}\t{r.Tenant}\t{state}\t{r.Source}\t{note}");
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> SecretsListAsync(AppsClient apps, string projectId, string appName, bool json, bool preview, CancellationToken ct)
    {
        var extra = await apps.ListSecretsAsync(projectId, appName, new AppSecretOptions(true), ct);
        if (extra is ApiFailure previewError)
        {
            return AppCliOutput.WriteApiFailure(previewError, "secrets", json);
        }
        var values = extra switch
        {
            AppSecretListResponse previews => previews.Items.Where(item => item.Preview).ToArray(),
            ApiFailure => throw new InvalidOperationException(),
        };
        if (preview)
        {
            return WriteSecretsList(new AppSecretListResponse(values), json);
        }
        return await apps.ListSecretsAsync(projectId, appName, ct).ConfigureAwait(false) switch
        {
            AppSecretListResponse list => WriteSecretsList(new AppSecretListResponse([.. list.Items, .. values]), json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "secrets", json),
        };
    }

    private static int WriteSecretsList(AppSecretListResponse list, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(list);
        }

        if (list.Items.Count == 0)
        {
            Console.WriteLine("No secrets configured.");
            return AppExitCodes.Ok;
        }

        Console.WriteLine("NAME\tENVIRONMENT\tKIND\tVERSION\tBYTES\tEXPIRES\tUPDATED");
        foreach (var s in list.Items)
        {
            var expires = s.CertificateNotAfter?.ToString("u") ?? "-";
            Console.WriteLine($"{s.Name}\t{(s.Preview ? "preview" : "production")}\t{s.Kind}\t{s.Version}\t{s.ByteLength}\t{expires}\t{s.UpdatedAt:u}");
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> SecretsGetAsync(AppsClient apps, string projectId, string appName, string name, bool json, bool preview, CancellationToken ct)
    {
        return await apps.GetSecretAsync(projectId, appName, name, new AppSecretOptions(preview), ct).ConfigureAwait(false) switch
        {
            AppSecretMetadata meta => WriteSecretMeta(meta, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "secrets", json),
        };
    }

    internal static async Task<int> SecretsSetAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string name,
        string kind,
        string? filePath,
        bool fromStdin,
        string? passwordFile,
        bool passwordStdin,
        bool json,
        bool preview, CancellationToken ct)
    {
        var input = await AppSecretInput.ReadAsync(name, kind, filePath, fromStdin, passwordFile, passwordStdin, ct).ConfigureAwait(false);
        if (input is TerraScale.Hosting.HostingError err)
        {
            return AppCliOutput.WriteHostingError(err, json);
        }

        var payload = input switch
        {
            AppSecretPayload p => p,
            TerraScale.Hosting.HostingError => throw new InvalidOperationException(),
        };
        var req = new PutAppSecretRequest(payload.Kind, payload.Value, payload.Password);
        return await apps.SetSecretAsync(projectId, appName, name, req, new AppSecretOptions(preview), ct).ConfigureAwait(false) switch
        {
            AppSecretMetadata meta => WriteSecretMeta(meta, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "secrets", json),
        };
    }

    private static int WriteSecretMeta(AppSecretMetadata meta, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(meta);
        }

        Console.WriteLine($"{AppAnsi.Bold(meta.Name)}  {(meta.Preview ? "preview" : "production")}  {meta.Kind}  v{meta.Version}  {meta.ByteLength} bytes");
        if (meta.CertificateNotAfter is { } notAfter)
        {
            Console.WriteLine($"Certificate expires  {notAfter:u}");
        }

        Console.WriteLine($"Updated  {meta.UpdatedAt:u}  by {meta.UpdatedBy}");
        return AppExitCodes.Ok;
    }

    internal static async Task<int> SecretsDeleteAsync(AppsClient apps, string projectId, string appName, string name, bool json, bool preview, CancellationToken ct)
    {
        return await apps.DeleteSecretAsync(projectId, appName, name, new AppSecretOptions(preview), ct).ConfigureAwait(false) switch
        {
            AppSecretDeletedResponse deleted => json
                ? AppCliOutput.WriteJson(deleted)
                : WriteSecretDeleted(deleted),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "secrets", json),
        };
    }

    private static int WriteSecretDeleted(AppSecretDeletedResponse deleted)
    {
        Console.WriteLine($"Deleted secret {AppAnsi.Bold(deleted.Name)}");
        return AppExitCodes.Ok;
    }

    internal static async Task<int> LogsAsync(
        AppsClient apps,
        string projectId,
        string appName,
        AppLogFilter filter,
        bool follow,
        bool json,
        CancellationToken ct)
    {
        if (!follow)
        {
            return await apps.GetLogsAsync(projectId, appName, filter, ct).ConfigureAwait(false) switch
            {
                AppLogsResponse page => WriteLogsPage(page, json),
                ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "logs", json),
            };
        }

        await foreach (var ev in apps.StreamLogsAsync(projectId, appName, filter, ct).ConfigureAwait(false))
        {
            switch (ev)
            {
                case AppLogItem item:
                    if (json)
                    {
                        AppLogFormatting.WriteJsonItem(item);
                    }
                    else
                    {
                        Console.Out.WriteLine(AppLogFormatting.FormatItem(item));
                    }

                    break;
                case AppLogGapEvent gap:
                    if (!json)
                    {
                        Console.Error.WriteLine(AppAnsi.Yellow($"gap on {gap.Node}: {gap.Missed} entries missed", error: true));
                    }

                    break;
                case AppLogServersEvent servers when !json && servers.UnavailableServers.Count > 0:
                    foreach (var down in servers.UnavailableServers)
                    {
                        Console.Error.WriteLine(AppAnsi.Yellow($"server unavailable: {down.Node} ({down.Region}): {down.Reason}", error: true));
                    }

                    break;
                case AppLogServersEvent:
                    break;
                case ApiFailure failure:
                    return AppCliOutput.WriteApiFailure(failure, "logs", json);
            }
        }

        return AppExitCodes.Ok;
    }

    private static int WriteLogsPage(AppLogsResponse page, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(page);
        }

        foreach (var down in page.UnavailableServers)
        {
            Console.Error.WriteLine(AppAnsi.Yellow($"server unavailable: {down.Node} ({down.Region}): {down.Reason}", error: true));
        }

        if (page.Gap)
        {
            Console.Error.WriteLine(AppAnsi.Yellow($"gap detected: {page.Missed} entries missed", error: true));
        }

        if (page.Items.Count == 0)
        {
            Console.WriteLine("No log entries.");
            return AppExitCodes.Ok;
        }

        foreach (var item in page.Items)
        {
            Console.WriteLine(AppLogFormatting.FormatItem(item));
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> PreviewsListAsync(AppsClient apps, string projectId, string appName, bool json, CancellationToken ct)
    {
        return await apps.ListPreviewsAsync(projectId, appName, ct).ConfigureAwait(false) switch
        {
            HostedPreviewList list => WritePreviewsList(list, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "preview", json),
        };
    }

    private static int WritePreviewsList(HostedPreviewList list, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(list);
        }

        if (list.Items.Count == 0)
        {
            Console.WriteLine("No active previews.");
            return AppExitCodes.Ok;
        }

        Console.WriteLine("VERSION\tURL\tEXPIRES\tSHARED");
        foreach (var p in list.Items)
        {
            var shared = (p.SharesLiveDatabases || p.SharesLiveBuckets) ? AppAnsi.Yellow("live") : "isolated";
            Console.WriteLine($"{p.ShortVersion}\t{p.Url}\t{p.ExpiresAt:u}\t{shared}");
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> PreviewGetAsync(AppsClient apps, string projectId, string appName, string version, bool json, CancellationToken ct)
    {
        return await apps.GetPreviewAsync(projectId, appName, version, ct).ConfigureAwait(false) switch
        {
            HostedPreviewInfo info => WritePreviewInfo(info, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "preview", json),
        };
    }

    private static int WritePreviewInfo(HostedPreviewInfo preview, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(preview);
        }

        Console.WriteLine($"{AppAnsi.Bold(preview.Name)}  {preview.ShortVersion}");
        Console.WriteLine($"URL      {AppAnsi.Cyan(preview.Url)}");
        Console.WriteLine($"Version  {preview.Version}");
        Console.WriteLine($"Expires  {preview.ExpiresAt:u}");
        if (!string.IsNullOrWhiteSpace(preview.BindingWarning))
        {
            Console.Error.WriteLine(AppAnsi.Yellow(preview.BindingWarning, error: true));
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> PreviewDeleteAsync(AppsClient apps, string projectId, string appName, string version, bool json, CancellationToken ct)
    {
        return await apps.DeletePreviewAsync(projectId, appName, version, ct).ConfigureAwait(false) switch
        {
            DeletedAppPreviewResponse deleted => json
                ? AppCliOutput.WriteJson(deleted)
                : WritePreviewDeleted(deleted),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "preview", json),
        };
    }

    private static int WritePreviewDeleted(DeletedAppPreviewResponse deleted)
    {
        Console.WriteLine($"Deleted preview {AppAnsi.Bold(deleted.ShortVersion)}");
        return AppExitCodes.Ok;
    }

    internal static async Task<int> PromoteAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string version,
        string? expectedVersion,
        bool autoRollback,
        bool json,
        CancellationToken ct)
    {
        var req = new PromoteAppPreviewRequest(
            expectedVersion,
            autoRollback ? new AppAutoRollbackConfig(Enabled: true) : new AppAutoRollbackConfig(Enabled: false));
        return await apps.PromotePreviewAsync(projectId, appName, version, req, ct).ConfigureAwait(false) switch
        {
            HostedRolloutAppInfo info => json
                ? AppCliOutput.WriteJson(info)
                : WritePromoted(info),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "promote", json),
        };
    }

    private static int WritePromoted(HostedRolloutAppInfo info)
    {
        Console.WriteLine($"{AppAnsi.Green("Promoted")} {AppAnsi.Bold(info.Name)}  {AppAnsi.Dim(AppCliOutput.ShortVersion(info.Version))}");
        Console.WriteLine($"URL  {AppAnsi.Cyan(info.Url)}");
        if (info.RollbackGuard is { Status: "armed" } guard)
        {
            Console.WriteLine($"Auto-rollback  armed until {guard.ExpiresAt:u} (window {guard.WindowSeconds}s, min {guard.MinRequests} req)");
        }

        return AppExitCodes.Ok;
    }
}
