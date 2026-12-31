using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Hosting.GitHub;
using TerraScale.Server.Features.Hosting.Management;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Rollouts;

internal static class PreviewRights
{
    internal static async ValueTask<bool> CanCopyAsync(RequestAuth auth, HttpContext context, ProjectInfo project, CancellationToken ct)
    {
        if (GitHubTrustStore.PreviewFor(context) is { } grant)
        {
            return grant.Data == "copy";
        }
        return await auth.ResolveCallerAsync(context, ct) switch
        {
            AuthenticatedUser => ProjectRoles.Parse(project.Role) >= ProjectRole.Admin,
            AuthenticatedApiKey key => !key.IsTenantToken && key.TenantAccess.IsAll &&
                key.Scopes.HasFlag(ApiKeyScopes.DbAdmin | ApiKeyScopes.DbRead),
            UnauthorizedCaller => false,
        };
    }
}

internal sealed class PreviewDataService(AppRolloutStore store, SystemStore system, ForkService forks, ResolveAppLimits limits, TimeProvider time, ServerConfig config)
{
    internal async ValueTask<IResult> PrepareAsync(HttpContext context, ProjectInfo project, string app, PreviewDataRequest request, CancellationToken ct)
    {
        if (!AppOrigins.IsValidName(app) || !AppPreviewAddress.ValidKey(request.Key) || request.Data is not ("copy" or "empty" or "live"))
        {
            return RequestAuth.ErrorResult(400, "invalid_preview", "Choose empty, copy or live and a key of 1 to 40 lowercase letters, digits or hyphens.");
        }

        var key = new AppKey(project.Id, app);
        var loaded = await store.GetAsync(key, ct);
        if (loaded is HostingError loadError)
        {
            return AppEndpointSupport.Error(loadError);
        }
        var current = loaded switch
        {
            AppRolloutRecord record => record,
            HostingError => throw new System.Diagnostics.UnreachableException(),
        };
        var parsed = AppManifestReader.Read(request.Manifest, await limits(project.Id, ct));
        if (parsed is HostingError invalid)
        {
            return AppEndpointSupport.Error(invalid);
        }
        var manifest = parsed switch
        {
            AppManifest value => value,
            HostingError => throw new System.Diagnostics.UnreachableException(),
        };
        if (manifest.Name != app)
        {
            return AppEndpointSupport.Error(HostingError.Invalid("Use the same app name in the manifest and URL."));
        }
        if (request.Data == "live")
        {
            return Accepted(new PreviewDataResponse("ready", []));
        }
        if (manifest.Databases.Values.Any(d => d.Tenant || string.IsNullOrEmpty(d.Name)))
        {
            return RequestAuth.ErrorResult(400, "unsupported_source", "Tenant databases cannot be copied. Choose live or remove tenant bindings.");
        }

        var now = time.GetUtcNow();
        var pending = (current.Pending ?? []).Where(p => p.ExpiresAt > now).ToList();
        var previous = pending.FirstOrDefault(p => p.Key == request.Key);
        var active = current.Previews.FirstOrDefault(p => p.Key == request.Key && p.ExpiresAt > now);
        pending.RemoveAll(p => p.Key == request.Key);
        if (pending.Count >= AppRolloutLimits.MaxPreviews || (active is null && current.Previews.Count(p => p.ExpiresAt > now) >= AppRolloutLimits.MaxPreviews))
        {
            return RequestAuth.ErrorResult(409, "preview_limit", "Delete an unused preview and try again.");
        }
        var owner = $"{app}/{request.Key}";
        var databases = new List<PreviewDatabase>();
        var waiting = false;
        string? failure = null;
        foreach (var (bind, definition) in manifest.Databases)
        {
            var source = definition.Name!;
            var name = previous?.Data == request.Data && !(request.Refresh && previous.Progress.State == "failed")
                ? previous.Progress.Databases.FirstOrDefault(d => d.Bind == bind && d.Source == source)?.Name
                : null;
            if (previous is null && !request.Refresh && active?.Data == request.Data &&
                AppPreviewManifest.SummarizeBindings(active.Release.Manifest, null, null).EffectiveDatabases.GetValueOrDefault(bind) == source)
            {
                name = active.DatabaseOverrides?.GetValueOrDefault(bind);
            }
            DatabaseInfo? destination = null;
            if (!string.IsNullOrEmpty(name))
            {
                switch (await system.GetDatabaseByNameAsync(project.Id, name, ct))
                {
                    case DatabaseInfo db when db.Fork?.PreviewOwner == owner && db.Fork.Source == source:
                        destination = db;
                        break;
                    case SystemNotFound when request.Refresh:
                        break;
                    case DatabaseInfo or SystemNotFound:
                        databases.Add(new PreviewDatabase(bind, source, name, 0, 0, "failed"));
                        failure = "The preview database is missing. Run ts preview --refresh-data.";
                        continue;
                    case SystemStorageError:
                        return AppEndpointSupport.Error(HostingError.Storage());
                }
            }
            if (destination is null)
            {
                var lookup = await AppManagementSupport.ResolveBoundDatabaseAsync(system, config, key, manifest, bind, ct);
                if (lookup is not DatabaseInfo sourceDb)
                {
                    return lookup switch
                    {
                        BindingUnavailable => RequestAuth.ErrorResult(404, "database_not_found", $"Check database '{source}' before making a preview."),
                        DatabaseCopying => DatabaseReadiness.Conflict(),
                        DatabaseInfo => throw new System.Diagnostics.UnreachableException(),
                    };
                }
                var authorized = new AuthorizedDatabase(project, sourceDb, SystemStore.ResolveEngineKey(project.Id, source));
                switch (await forks.StartAsync(context, authorized, new ForkDatabaseRequest(request.Data, request.Key), owner, ct))
                {
                    case ForkRefused { Code: "fork_in_progress" }:
                        waiting = true;
                        databases.Add(new PreviewDatabase(bind, source, "", 0, 0, "copying"));
                        continue;
                    case ForkRefused refused:
                        return RequestAuth.ErrorResult(refused.Status, refused.Code, refused.Message);
                    case DatabaseInfo created:
                        destination = created;
                        break;
                }
            }

            var fork = destination!.Fork!;
            databases.Add(new PreviewDatabase(bind, source, destination.Name, fork.DocumentsCopied, fork.DocumentsTotal, fork.State));
            if (fork.State == "failed")
            {
                failure = fork.Error ?? "The copy failed. Run ts preview --refresh-data.";
            }
        }
        var state = failure is not null ? "failed" : databases.Any(d => d.State != "ready") ? "copying" : "ready";
        var progress = new PreviewDataResponse(state, databases, failure, waiting ? "waiting" : null);
        pending.Add(new PreviewDataSet(request.Key, request.Data, now.AddHours(1), progress));
        return await store.SaveConditionalAsync(key, current.UpdatedAt, null, null, false, null, false, null, false, ct, pending: pending) switch
        {
            AppRolloutRecord => Accepted(progress),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }

    private static IResult Accepted(PreviewDataResponse progress) =>
        Results.Json(progress, HostingJson.Options, statusCode: 202);
}

public sealed class PreviewForkCleanup(AppRolloutStore store, SystemStore system, TimeProvider time)
{
    private static IEnumerable<(string Owner, string Name)> Copies(AppRolloutRecord record)
    {
        foreach (var preview in record.Previews)
        {
            if (preview.Key is not null && preview.Data is "empty" or "copy" && preview.DatabaseOverrides is { } bindings)
            {
                foreach (var name in bindings.Values)
                {
                    yield return ($"{record.Key.Name}/{preview.Key}", name);
                }
            }
        }
        foreach (var pending in record.Pending ?? [])
        {
            foreach (var db in pending.Progress.Databases)
            {
                if (!string.IsNullOrEmpty(db.Name))
                {
                    yield return ($"{record.Key.Name}/{pending.Key}", db.Name);
                }
            }
        }
    }

    internal async ValueTask ReleaseAsync(AppRolloutRecord previous, AppRolloutRecord current, CancellationToken ct)
    {
        foreach (var (owner, name) in Copies(previous).Except(Copies(current)))
        {
            if (!current.Previews.Any(p => p.DatabaseOverrides?.Values.Contains(name) == true)
                && await system.GetDatabaseByNameAsync(current.Key.ProjectId, name, ct) is DatabaseInfo { Fork.State: "ready" } db
                && db.Fork.PreviewOwner == owner)
            {
                await system.DeletePreviewForkAsync(db, ct);
            }
        }
    }

    internal async ValueTask SweepAsync(CancellationToken ct)
    {
        await foreach (var db in system.ListPreviewForksAsync(ct))
        {
            if (db.Fork is not { State: "ready", PreviewOwner: { } owner } || db.CreatedAt > time.GetUtcNow().AddMinutes(-5))
            {
                continue;
            }
            var slash = owner.IndexOf('/');
            if (slash <= 0 || !AppPreviewAddress.ValidKey(owner[(slash + 1)..]) || !AppOrigins.IsValidName(owner[..slash]))
            {
                continue;
            }
            var key = new AppKey(db.ProjectId, owner[..slash]);
            var safe = await store.GetAsync(key, ct) switch
            {
                AppRolloutRecord record => !record.Previews.Any(p => p.DatabaseOverrides?.Values.Contains(db.Name) == true)
                    && record.Pending?.Any(p => p.Progress.Databases.Any(d => d.Name == db.Name)) != true,
                HostingError error => error.Status == 404,
            };
            if (safe)
            {
                await system.DeletePreviewForkAsync(db, ct);
            }
        }
    }
}
