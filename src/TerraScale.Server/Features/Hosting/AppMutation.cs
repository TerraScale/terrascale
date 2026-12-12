using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

internal readonly union AppMutationResult(HostedAppInfo, DeletedAppResponse, InvokeAppResponse, HostingError);

internal sealed partial record AppMutation(
    AppKey Key,
    DeployAppRequest? Deploy = null,
    RollbackAppRequest? Rollback = null,
    InvokeAppRequest? Invoke = null,
    bool Delete = false)
{
    public bool Valid => Key is { ProjectId.Length: 26 } && Key.ProjectId.All(char.IsAsciiLetterOrDigit)
        && AppOrigins.IsValidName(Key.Name)
        && (Deploy, Rollback, Invoke, Delete) is
            ({ Component: not null }, null, null, false) or
            (null, not null, null, false) or
            (null, null, not null, false) or
            (null, null, null, true);

    public async ValueTask<AppMutationResult> ApplyAsync(AppService apps, CancellationToken ct)
    {
        if (Deploy is not null)
        {
            return Release(await apps.DeployAsync(Key, Deploy, ct));
        }
        if (Rollback is not null)
        {
            return Release(await apps.RollbackAsync(Key, Rollback, ct));
        }
        if (Invoke is not null)
        {
            return await InvokeAsync(apps, Invoke, ct);
        }
        if (!Delete)
        {
            return HostingError.Invalid("Select an application operation.");
        }
        return await apps.DeleteAsync(Key, ct) switch
        {
            HostingSuccess => new DeletedAppResponse(Key.Name),
            HostingError error => error,
        };
    }

    private static AppMutationResult Release(HostedAppResult result) => result switch
    {
        HostedAppInfo info => info,
        HostingError error => error,
    };

    private async ValueTask<AppMutationResult> InvokeAsync(AppService service, InvokeAppRequest request, CancellationToken ct)
    {
        if (request.Path is not { Length: <= 256 } || !ApiPath().IsMatch(request.Path))
        {
            return HostingError.Invalid("Use a path under /api/ of up to 256 characters with ASCII letters, digits, hyphens or underscores in each segment.");
        }
        if (request.Body is null || Encoding.UTF8.GetByteCount(request.Body) > HostingLimits.MaxRequestBytes)
        {
            return HostingError.Invalid($"Supply a body of up to {HostingLimits.MaxRequestBytes} UTF-8 bytes.");
        }
        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return HostingError.Invalid("Expected version must be a lowercase SHA-256 digest.");
        }
        var empty = FrozenDictionary<string, string>.Empty;
        var input = new AppRequest("POST", request.Path, "", empty, empty, request.Body, IsAdmin: true);
        return await service.ExecuteAsync(Key, input, request.ExpectedVersion, ct) switch
        {
            AppExecution { Reply: var reply, Version: var version } =>
                new InvokeAppResponse(reply.Status, reply.Body!, reply.Format ?? "text", version),
            HostingError error => error,
        };
    }

    [GeneratedRegex(@"\A/api/[a-zA-Z0-9_-]+(?:/[a-zA-Z0-9_-]+)*\z")]
    private static partial Regex ApiPath();
}
