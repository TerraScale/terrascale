using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class InternalOAuthHelper(PeerAuth peerAuth, SystemStore systemStore, ServerConfig config, PlatformBootstrap bootstrap)
{
    private const int MaxOperatorLength = 128;

    internal async ValueTask<IResult> WithProjectAsync(
        HttpContext context,
        Func<string, CancellationToken, ValueTask<IResult>> handle,
        CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(context);
        return peerAuth.Verify(context) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ResolveAsync(AuthHttp.RouteValue(context, "projectId"), cancellationToken) switch
            {
                ProjectInfo project => await handle(project.Id, cancellationToken),
                SystemNotFound missing => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", missing.Message),
                SystemStorageError failure => StorageError(failure),
            },
        };
    }

    private async ValueTask<ProjectLookupOutcome> ResolveAsync(string projectId, CancellationToken cancellationToken)
    {
        if (projectId != "platform")
        {
            return await systemStore.GetProjectAsync(projectId, cancellationToken);
        }

        var lookup = await systemStore.GetProjectAsync(PlatformIdentity.ProjectId, cancellationToken);
        return lookup switch
        {
            ProjectInfo project => project,
            SystemNotFound missing when config.PlatformOwnerEmail.Length > 0 =>
                await systemStore.FindUserByEmailAsync(config.PlatformOwnerEmail, cancellationToken) switch
                {
                    UserInfo owner when bootstrap.CanBootstrapOwner(owner) => await EnsurePlatformAsync(owner, cancellationToken),
                    UserInfo => missing,
                    UserNotFound => missing,
                    SystemStorageError failure => failure,
                },
            SystemNotFound missing => missing,
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<ProjectLookupOutcome> EnsurePlatformAsync(UserInfo owner, CancellationToken cancellationToken)
    {
        await bootstrap.EnsureForUserIfOwnerAsync(owner, cancellationToken);
        return await systemStore.GetProjectAsync(PlatformIdentity.ProjectId, cancellationToken);
    }

    internal static CredentialAuthor Operator(HttpContext context)
    {
        var values = context.Request.Headers["X-TerraScale-Operator"];
        var value = values.Count == 1 ? values[0]?.Trim() : null;
        var actor = value is { Length: > 0 and <= MaxOperatorLength }
            && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '@' or '+' or ':')
                ? value
                : "orchestrator";
        return new CredentialAuthor(actor, $"operator:{actor}", null);
    }

    internal static IResult ClientNotFound(OAuthClientNotFound missing) =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "oauth_client_not_found", $"OAuth client '{missing.ClientId}' not found.");

    internal static IResult StorageError(SystemStorageError failure) =>
        RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Message);
}
