using Microsoft.Extensions.Logging;
using TerraScale.Engine.Storage;

namespace TerraScale.Hosting;

public sealed partial class AppService(
    AppCatalog catalog,
    AppStateStore states,
    AppDocumentStore documents,
    AppBundles bundles,
    AppOrigins origins,
    AppRuntime runtime,
    AppQuota quota,
    AppFiles files,
    AppMerchantDirectory merchants,
    TimeProvider time,
    ILogger<AppService> logger,
    AppRegions regions,
    PublishFirstRelease? publishFirst = null) : IDisposable
{
    private readonly KeyedGatePool gates = new();
    private static readonly IReadOnlyDictionary<string, string> NoFields = new Dictionary<string, string>(StringComparer.Ordinal);
    private static readonly HostingError InvalidName = HostingError.Invalid(
        "Use 1–32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.");

    public async ValueTask<HostedListResult> ListAsync(string projectId, CancellationToken cancellationToken) =>
        await catalog.ListAsync(projectId, cancellationToken) switch
        {
            AppRecords records => new HostedAppList(records.Items.Select(Describe).ToArray()),
            HostingError error => error,
        };

    public async ValueTask<HostedAppResult> GetAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        return Describe(await catalog.GetAsync(key, cancellationToken));
    }

    public async ValueTask<HostedAppResult> DeployAsync(AppKey key, DeployAppRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }
        if (request.CreateOnly && request.ExpectedVersion is not null)
        {
            return HostingError.Invalid("Choose either create-only deployment or an expected version.");
        }
        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return HostingError.Invalid("Expected version must be a lowercase SHA-256 digest.");
        }

        using var lease = await gates.AcquireAsync(key.ProjectId, cancellationToken);
        if (AppBundles.Unpack(request.Component) is not { } component)
        {
            return HostingError.Invalid("Supply a Wasm component up to 4 MiB, within 1 MiB raw or gzip encoded.");
        }
        if (request.ReadOnly && request.Database is null)
        {
            return HostingError.Invalid("Read-only access requires a project database.");
        }
        var version = AppBundles.Digest(component);
        var existing = await catalog.GetAsync(key, cancellationToken);
        return existing switch
        {
            AppRecord when request.CreateOnly => new HostingError(409, "app_already_exists", "Choose a new app name or deploy from the existing app."),
            AppRecord current when request.ExpectedVersion is not null && request.ExpectedVersion != current.Version => HostingError.Conflict(),
            AppRecord current => await DeployReleaseAsync(key, current, version, component, request, cancellationToken),
            HostingError { Status: 404 } when request.ExpectedVersion is not null => HostingError.Conflict(),
            HostingError { Status: 404 } => await catalog.ListAsync(key.ProjectId, cancellationToken) switch
            {
                AppRecords list when list.Items.Count >= HostingLimits.MaxApps =>
                    new HostingError(409, "app_limit", $"A project can host up to {HostingLimits.MaxApps} apps."),
                AppRecords => await DeployReleaseAsync(key, null, version, component, request, cancellationToken),
                HostingError failure => failure,
            },
            HostingError error => error,
        };
    }

    private async ValueTask<HostedAppResult> DeployReleaseAsync(AppKey key, AppRecord? current, string version,
        byte[] component, DeployAppRequest request, CancellationToken ct)
        => regions.Resolve(current, request.Placement) switch
        {
            AppPlan plan => await BindReleaseAsync(key, current, version, component, request, plan, ct),
            HostingError error => error,
        };

    private async ValueTask<HostedAppResult> BindReleaseAsync(AppKey key, AppRecord? current, string version,
        byte[] component, DeployAppRequest request, AppPlan plan, CancellationToken ct)
    {
        if (request.Database is null)
        {
            return await PrepareAsync(key, current, version, component, request.Component, null, plan, ct);
        }
        return await documents.ResolveAsync(key, request.Database, ct) switch
        {
            AppDatabaseLocation location when !DatabaseAvailable(location, plan.Placement) =>
                HostingError.Invalid("Choose a database available in every selected application region."),
            AppDatabaseLocation location => await PrepareAsync(key, current, version, component, request.Component,
                new AppDatabase(request.Database, location.Id, request.ReadOnly), plan, ct),
            HostingError error => error,
        };
    }

    private bool DatabaseAvailable(AppDatabaseLocation location, AppPlacement? placement) =>
        location.Regions is not { Count: > 0 }
        || (placement is null
            ? location.Regions.Contains(regions.Region, StringComparer.OrdinalIgnoreCase)
            : placement.Regions.All(r => location.Regions.Contains(r, StringComparer.OrdinalIgnoreCase)));

    public async ValueTask<HostedAppResult> RollbackAsync(AppKey key, RollbackAppRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }
        if ((request.Version is not null && !AppOrigins.IsValidVersion(request.Version))
            || (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion)))
        {
            return HostingError.Invalid("Use the full lowercase SHA-256 version from the release history.");
        }

        using var lease = await gates.AcquireAsync(key.ProjectId, cancellationToken);
        return await catalog.GetAsync(key, cancellationToken) switch
        {
            AppRecord current when request.ExpectedVersion is not null && request.ExpectedVersion != current.Version => HostingError.Conflict(),
            AppRecord current => await ReactivateAsync(current, request.Version, cancellationToken),
            HostingError error => error,
        };
    }

    private async ValueTask<HostedAppResult> ReactivateAsync(AppRecord current, string? version, CancellationToken ct)
    {
        if (regions.Denied(current, true) is HostingError denied)
        {
            return denied;
        }
        var release = version is null
            ? current.Releases.ElementAtOrDefault(1)
            : current.Releases.FirstOrDefault(item => item.Version == version);
        if (release is null)
        {
            return version is null
                ? new HostingError(409, "no_previous_release", "This app has no previous release.")
                : HostingError.Missing();
        }
        if (release.Version == current.Version)
        {
            return Describe(current);
        }

        if (release.Database is { } db)
        {
            var available = await documents.ResolveAsync(current.Key, db.Name, ct) switch
            {
                AppDatabaseLocation location => location.Id == db.Id && DatabaseAvailable(location, current.Placement),
                HostingError => false,
            };
            if (!available)
            {
                return new HostingError(409, "database_unavailable", "The release requires its original database in every application region.");
            }
        }
        return await bundles.GetAsync(current.Key, release.Version, ct) switch
        {
            byte[] component => await PrepareAsync(current.Key, current, release.Version, component, null, release.Database,
                new AppPlan(current.Placement, current.WriterNode), ct),
            HostingError error => error,
        };
    }

    private async ValueTask<HostedAppResult> PrepareAsync(
        AppKey key, AppRecord? current, string version, byte[] component, byte[]? package, AppDatabase? database, AppPlan plan, CancellationToken ct)
    {
        var previous = current?.Releases ?? [];
        var release = previous.FirstOrDefault(item => item.Version == version);
        if (release is not null && release.Database != database)
        {
            return new HostingError(409, "database_binding_changed",
                "A release keeps its original database access. Specify the same access or build a new version.");
        }
        if (current is not null && current.Version == version)
        {
            return Describe(current);
        }
        var uploadedLocally = false;
        if (await CheckReleaseAsync(key, version, component, database, plan.Placement, ct) is HostingError invalid)
        {
            return invalid;
        }

        if (release is null)
        {
            if (package is null)
            {
                return HostingError.Missing();
            }
            if (current is not null || publishFirst is null)
            {
                if (await quota.WriteAsync(key, package.Length,
                    token => bundles.PutAsync(key, version, package, token), ct) is HostingError failure)
                {
                    return failure;
                }
                uploadedLocally = true;
            }
            release = new AppRelease(version, time.GetUtcNow(), component.Length, database, plan.Placement);
        }

        AppRelease[] next = [release, .. previous.Where(item => item.Version != version).Take(HostingLimits.MaxReleases - 1)];
        AppRecordResult saved = HostingError.Storage();
        using (await gates.AcquireAsync(key.Id, CancellationToken.None))
        {
            if (current is not null && await CheckReleaseAsync(key, version, component, database, plan.Placement, CancellationToken.None) is HostingError error)
            {
                saved = error;
            }
            else if (current is null && publishFirst is not null)
            {
                var ran = false;
                var gated = await quota.WriteAsync(key, package!.Length, async token =>
                {
                    ran = true;
                    var published = await publishFirst(key, release, package, plan.WriterNode, token);
                    saved = published;
                    return published switch
                    {
                        AppRecord => new HostingSuccess(),
                        HostingError failure => failure,
                    };
                }, CancellationToken.None);
                if (!ran)
                {
                    saved = gated switch
                    {
                        HostingSuccess => HostingError.Storage(),
                        HostingError failure => failure,
                    };
                }
            }
            else
            {
                saved = await catalog.SaveAsync(key, next, current?.UpdatedAt, plan.WriterNode, CancellationToken.None);
            }
        }
        if (saved is HostingError { Code: not "app_catalog_pending" } && uploadedLocally)
        {
            await RemoveUnpublishedAsync(key, version);
        }
        if (saved is AppRecord && previous.Count == HostingLimits.MaxReleases && !next.Contains(previous[^1]))
        {
            if (await bundles.DeleteAsync(key, previous[^1].Version, CancellationToken.None) is HostingError)
            {
                CleanupFailed(logger);
            }
        }
        return Describe(saved);
    }

    private async ValueTask<HostingResult> CheckReleaseAsync(
        AppKey key, string version, byte[] component, AppDatabase? database, AppPlacement? placement, CancellationToken ct)
    {
        var request = new AppRequest("GET", "/", "", NoFields, NoFields, "");
        var preflight = await EvaluateAsync(key, version, request, component, database, placement, ct);
        return preflight switch
        {
            ApplicationOutput { Reply.Status: >= 400 } => HostingError.Invalid("The app must return a successful response at /."),
            ApplicationOutput output => AppValidation.Validate(output.Reply, request.Method),
            HostingError { Status: 502 } => HostingError.Invalid("The component failed to handle GET /. Check its imports, entry point and response."),
            HostingError error => error,
        };
    }

    private async ValueTask RemoveUnpublishedAsync(AppKey key, string version)
    {
        var unused = await catalog.GetAsync(key, CancellationToken.None) switch
        {
            AppRecord record => record.Releases.All(r => r.Version != version),
            HostingError error => error.Status == 404,
        };
        if (unused && await bundles.DeleteAsync(key, version, CancellationToken.None) is HostingError)
        {
            CleanupFailed(logger);
        }
    }

    public async ValueTask<HostingResult> DeleteAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        using var lease = await gates.AcquireAsync(key.ProjectId, cancellationToken);
        using var deactivation = await gates.AcquireAsync(key.Id, cancellationToken);
        var existing = await catalog.GetAsync(key, cancellationToken);
        return existing switch
        {
            AppRecord record => await RemoveAsync(record, cancellationToken),
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> RemoveAsync(AppRecord record, CancellationToken ct)
    {
        if (regions.Denied(record, true) is HostingError denied)
        {
            return denied;
        }
        if (await catalog.DeleteAsync(record, ct) is HostingError failure)
        {
            return failure;
        }
        if (await files.PurgeAsync(record.Key, CancellationToken.None) is HostingError)
        {
            FileCleanupFailed(logger);
        }
        foreach (var release in record.Releases)
        {
            if (await bundles.DeleteAsync(record.Key, release.Version, CancellationToken.None) is HostingError)
            {
                CleanupFailed(logger);
            }
        }
        return new HostingSuccess();
    }

    private HostedAppResult Describe(AppRecordResult result) => result switch
    {
        AppRecord record => Describe(record),
        HostingError error => error,
    };

    private HostedAppInfo Describe(AppRecord record) =>
        new(record.Key.ProjectId, record.Key.Name, origins.Url(record.Key), record.Version, record.UpdatedAt, record.Releases);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not remove an inactive application component.")]
    private static partial void CleanupFailed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not finish removing deleted application files.")]
    private static partial void FileCleanupFailed(ILogger logger);

    public void Dispose() => gates.Dispose();
}
