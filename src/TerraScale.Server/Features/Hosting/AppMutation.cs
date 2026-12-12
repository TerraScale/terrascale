using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

internal readonly union AppMutationResult(HostedAppInfo, DeletedAppResponse, InvokeAppResponse, HostingError);

internal readonly record struct AppMutationExecution(AppMutationResult Result, string? DatabaseKey = null);

internal readonly record struct AppMutationOutcome(
    AppMutationResult Result,
    CausalBookmark? Bookmark = null,
    string? DatabaseKey = null,
    AppPlacement? Placement = null);

internal sealed partial record AppMutation(
    AppKey Key,
    DeployAppRequest? Deploy = null,
    RollbackAppRequest? Rollback = null,
    InvokeAppRequest? Invoke = null,
    bool Delete = false)
{
    public bool Valid => Validate() is null;

    public HostingError? Validate()
    {
        if (Key is not { ProjectId.Length: 26 } || !Key.ProjectId.All(char.IsAsciiLetterOrDigit) || !AppOrigins.IsValidName(Key.Name))
        {
            return HostingError.Invalid("Choose a valid application and operation.");
        }
        var kind = (Deploy is not null ? 1 : 0) + (Rollback is not null ? 1 : 0) + (Invoke is not null ? 1 : 0) + (Delete ? 1 : 0);
        if (kind != 1)
        {
            return HostingError.Invalid("Choose a valid application and operation.");
        }
        if (Deploy is { } deploy)
        {
            if (deploy.Component is not { Length: > 0 and <= HostingLimits.MaxPackageBytes })
            {
                return HostingError.Invalid("Supply a Wasm component up to 4 MiB, within 1 MiB raw or gzip encoded.");
            }
            if (deploy.CreateOnly && deploy.ExpectedVersion is not null)
            {
                return HostingError.Invalid("Choose either create-only deployment or an expected version.");
            }
            if (deploy.ExpectedVersion is not null && !AppOrigins.IsValidVersion(deploy.ExpectedVersion))
            {
                return HostingError.Invalid("Expected version must be a lowercase SHA-256 digest.");
            }
            if (deploy.ReadOnly && deploy.Database is null)
            {
                return HostingError.Invalid("Read-only access requires a project database.");
            }
            if (deploy.Database is not null && !Identifiers.IsValidName(deploy.Database))
            {
                return HostingError.Invalid("Use a valid project database name.");
            }
        }
        if (Rollback is { } rollback
            && ((rollback.Version is not null && !AppOrigins.IsValidVersion(rollback.Version))
                || (rollback.ExpectedVersion is not null && !AppOrigins.IsValidVersion(rollback.ExpectedVersion))))
        {
            return HostingError.Invalid("Use the full lowercase SHA-256 version from the release history.");
        }
        if (Invoke is { } invoke)
        {
            if (invoke.Path is not { Length: <= 256 } || !ApiPath().IsMatch(invoke.Path))
            {
                return HostingError.Invalid("Use a path under /api/ of up to 256 characters with ASCII letters, digits, hyphens or underscores in each segment.");
            }
            if (invoke.Body is null || Encoding.UTF8.GetByteCount(invoke.Body) > HostingLimits.MaxRequestBytes)
            {
                return HostingError.Invalid($"Supply a body of up to {HostingLimits.MaxRequestBytes} UTF-8 bytes.");
            }
            if (invoke.ExpectedVersion is not null && !AppOrigins.IsValidVersion(invoke.ExpectedVersion))
            {
                return HostingError.Invalid("Expected version must be a lowercase SHA-256 digest.");
            }
        }
        return null;
    }

    public async ValueTask<AppMutationExecution> ApplyAsync(AppService apps, CancellationToken ct)
    {
        if (Deploy is not null)
        {
            return new(Release(await apps.DeployAsync(Key, Deploy, ct)));
        }
        if (Rollback is not null)
        {
            return new(Release(await apps.RollbackAsync(Key, Rollback, ct)));
        }
        if (Invoke is not null)
        {
            return await InvokeAsync(apps, Invoke, ct);
        }
        if (!Delete)
        {
            return new(HostingError.Invalid("Select an application operation."));
        }
        return await apps.DeleteAsync(Key, ct) switch
        {
            HostingSuccess => new AppMutationExecution(new DeletedAppResponse(Key.Name)),
            HostingError error => new AppMutationExecution(error),
        };
    }

    private static AppMutationResult Release(HostedAppResult result) => result switch
    {
        HostedAppInfo info => info,
        HostingError error => error,
    };

    private async ValueTask<AppMutationExecution> InvokeAsync(AppService service, InvokeAppRequest request, CancellationToken ct)
    {
        if (Validate() is { } invalid)
        {
            return new(invalid);
        }
        var empty = FrozenDictionary<string, string>.Empty;
        var input = new AppRequest("POST", request.Path, "", empty, empty, request.Body, IsAdmin: true);
        return await service.ExecuteAsync(Key, input, request.ExpectedVersion, ct) switch
        {
            AppExecution { Reply: var reply, Version: var version, DatabaseKey: var dbKey } =>
                new AppMutationExecution(
                    new InvokeAppResponse(reply.Status, reply.Body!, reply.Format ?? "text", version),
                    dbKey.Length > 0 ? dbKey : null),
            HostingError error => new AppMutationExecution(error),
        };
    }

    [GeneratedRegex(@"\A/api/[a-zA-Z0-9_-]+(?:/[a-zA-Z0-9_-]+)*\z")]
    private static partial Regex ApiPath();
}
