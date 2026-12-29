using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Abuse;

public sealed class AppEmailGate(CheckoutGate checkoutGate, SystemStore systemStore, ServerConfig config)
{
    public const string EmailUnverifiedCode = CheckoutGate.EmailUnverified;
    public const string EmailUnverifiedMessage =
        "The project owner must verify their email address before deploying apps, creating previews, promoting releases, or adding custom app domains.";

    public async ValueTask<AppEmailOutcome> CheckProjectOwnerAsync(string projectId, CancellationToken cancellationToken)
    {
        var projectOutcome = await systemStore.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        return projectOutcome switch
        {
            ProjectInfo project => await CheckOwnerAsync(project.OwnerId, cancellationToken).ConfigureAwait(false),
            SystemNotFound => new UserNotFound(),
            SystemStorageError error => error,
        };
    }

    public async ValueTask<AppEmailOutcome> CheckOwnerAsync(string ownerId, CancellationToken cancellationToken)
    {
        if (config.LocalServer is not null)
        {
            return new AppEmailVerified();
        }

        var email = await checkoutGate.EmailAsync(ownerId, cancellationToken).ConfigureAwait(false);
        return email switch
        {
            CheckoutEmailVerified => new AppEmailVerified(),
            CheckoutEmailUnverified => new AppEmailUnverified(EmailUnverifiedMessage),
            UserNotFound notFound => notFound,
            SystemStorageError error => error,
        };
    }

    public static IResult ToErrorResult(AppEmailOutcome outcome) => outcome switch
    {
        AppEmailVerified => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "internal_error", "Unexpected email verification state."),
        AppEmailUnverified unverified => RequestAuth.ErrorResult(
            StatusCodes.Status403Forbidden,
            EmailUnverifiedCode,
            unverified.Message),
        UserNotFound => RequestAuth.ErrorResult(
            StatusCodes.Status401Unauthorized,
            "unauthorized",
            "Project owner account no longer exists."),
        SystemStorageError error => RequestAuth.ErrorResult(
            StatusCodes.Status500InternalServerError,
            "storage_error",
            error.Message),
    };

    public static HostingError? ToHostingError(AppEmailOutcome outcome) => outcome switch
    {
        AppEmailVerified => null,
        AppEmailUnverified unverified => new HostingError(
            StatusCodes.Status403Forbidden,
            EmailUnverifiedCode,
            unverified.Message),
        UserNotFound => new HostingError(
            StatusCodes.Status401Unauthorized,
            "unauthorized",
            "Project owner account no longer exists."),
        SystemStorageError => HostingError.Storage(),
    };
}
