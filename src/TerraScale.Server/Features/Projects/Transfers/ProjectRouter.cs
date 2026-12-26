using System.Globalization;
using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed class ProjectRouter(ProjectAuthority authority, ProjectAuthorityClient client, ProjectCommands commands, TransferCancelWishes wishes, AuthCache authCache)
{
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    public async ValueTask<ProjectAuthorityReply> RunAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var stamped = command with { AuthorityNode = authority.AuthorityNodeName };
        var reply = await RouteAsync(stamped, cancellationToken);
        if (reply is { Status: StatusCodes.Status200OK } && command is { Kind: ProjectAuthorityKinds.DeleteProject, ProjectId: { Length: > 0 } deletedProjectId })
        {
            authCache.ForgetDeletedProject(deletedProjectId);
        }

        if (reply is { Status: StatusCodes.Status503ServiceUnavailable, Code: ProjectAuthority.UnavailableCode or ProjectAuthority.SyncingCode or ProjectAuthority.DisagreementCode }
            && command.Kind is ProjectAuthorityKinds.CancelTransfer or ProjectAuthorityKinds.CancelByToken
            && await wishes.SaveAsync(stamped, cancellationToken) is { } saved)
        {
            return saved;
        }

        return reply;
    }

    private async ValueTask<ProjectAuthorityReply> RouteAsync(ProjectAuthorityCommand stamped, CancellationToken cancellationToken) =>
        authority.Resolve() switch
        {
            ProjectAuthorityLocal => await authority.GuardAsync(client, cancellationToken) switch
            {
                { } refused => Unavailable(refused),
                null => await commands.ExecuteAsync(stamped, cancellationToken),
            },
            ProjectAuthorityRemote remote when OldBuildsDecideLocally(stamped.Kind) && await authority.RunsOldBuildAsync(client, remote.Peer, cancellationToken) => await commands.ExecuteAsync(stamped, cancellationToken),
            ProjectAuthorityRemote remote => await client.SendAsync(remote.Peer, stamped, cancellationToken),
            ProjectAuthorityUnavailable unavailable => Unavailable(unavailable),
        };

    private static bool OldBuildsDecideLocally(string kind) =>
        kind is ProjectAuthorityKinds.CreateProject or ProjectAuthorityKinds.RenameProject or ProjectAuthorityKinds.DeleteProject or ProjectAuthorityKinds.CloseAccount;

    public static ProjectAuthorityReply Unavailable(ProjectAuthorityUnavailable unavailable) =>
        new(unavailable.Retryable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status501NotImplemented, unavailable.Code, unavailable.Message, unavailable.Retryable);

    public static ProjectAuthorityReply Ok<T>(T body, int status = StatusCodes.Status200OK) =>
        new(status, Body: JsonSerializer.SerializeToElement(body, ServerJson.Options));

    public static ProjectAuthorityReply Error(int status, string code, string message, bool retryable = false) =>
        new(status, code, message, retryable);

    public static ProjectAuthorityReply Error(int status, string code, string message, object details) =>
        new(status, code, message, Body: JsonSerializer.SerializeToElement(details, ServerJson.Options));

    public static ProjectAuthorityReply Storage(SystemStorageError error) =>
        new(StatusCodes.Status503ServiceUnavailable, "storage_error", RequestAuth.SanitizeStorageDetail(error.Message), Retryable: true);

    public static T? Read<T>(ProjectAuthorityReply reply)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(reply);
        return reply.Body is { ValueKind: JsonValueKind.Object } body ? body.Deserialize<T>(ServerJson.Options) : null;
    }

    public static IResult ToResult(HttpContext context, ProjectAuthorityReply reply)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(reply);
        if (reply.Retryable)
        {
            context.Response.Headers.RetryAfter = ((int)RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        if (reply.Code is null && reply.Body is { } body)
        {
            return Results.Json(body, ServerJson.Options, statusCode: reply.Status);
        }

        if (reply.Body is { ValueKind: JsonValueKind.Object } details)
        {
            return Results.Json(new TransferApiError(reply.Code ?? "error", reply.Message ?? "Request failed.", context.TraceIdentifier, details), ServerJson.Options, statusCode: reply.Status);
        }

        return RequestAuth.ErrorResult(reply.Status, reply.Code ?? "error", reply.Message ?? "Request failed.");
    }
}

public sealed record TransferApiError(string Code, string Message, string? RequestId, JsonElement Details);
