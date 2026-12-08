using TerraScale.Dashboard.Pages.Account.Models;
using TerraScale.Dashboard.Pages.Account.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Account.Endpoints;

public abstract class AccountActionEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountRoutes.Key;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var outcome = await ExecuteCommandAsync(scope, form, cancellationToken);
        return outcome switch
        {
            AccountMutated mutated => PatchMutated(scope, mutated),
            AccountRedirected redirected => Redirect(redirected),
            AccountMfaSetupOpened opened => DatastarResults.Stream((writer, ct) => AccountRenderer.PatchMfaSetupAsync(writer, opened.Modal, ct)),
            AccountValidationFailed invalid => WorkspaceResponses.Invalid(invalid.Message),
            AccountApiFailed failed => failed.RefreshTab
                ? WorkspaceResponses.Failure(failed.Failure, AccountRenderer.For(viewModel, scope))
                : DashboardErrorMapper.Toast(failed.Failure),
            AccountRevokePartlyFailed partly => PartlyRevoked(scope, partly),
        };
    }

    protected abstract ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken);

    private DatastarResponse PartlyRevoked(DashboardTabScope scope, AccountRevokePartlyFailed partly)
    {
        var error = DashboardErrorMapper.Map(partly.Failure);
        return WorkspaceResponses.Failure(
            error with
            {
                Title = "Some sessions are still signed in",
                Message = $"Signed out {partly.Revoked} of {partly.Total} other sessions, then the server refused the next one: {error.Message}",
            },
            AccountRenderer.For(viewModel, scope));
    }

    private DatastarResponse PatchMutated(DashboardTabScope scope, AccountMutated mutated) =>
        WorkspaceResponses.Success(
            mutated.Title,
            mutated.Message,
            mutated.CloseMfaSetup
                ? (writer, error, ct) => RenderAndCloseMfaSetupAsync(writer, scope, error, ct)
                : AccountRenderer.For(viewModel, scope),
            mutated.ResetFormId);

    private async ValueTask RenderAndCloseMfaSetupAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardError? error,
        CancellationToken cancellationToken)
    {
        await AccountRenderer.RenderAsync(viewModel, writer, scope, error, cancellationToken);
        await AccountRenderer.CloseMfaSetupAsync(writer, cancellationToken);
    }

    private DatastarResponse Redirect(AccountRedirected redirected)
    {
        if (redirected.SignOut)
        {
            DashboardSession.SignOut(HttpContext);
        }

        return DatastarResults.Redirect(redirected.Destination);
    }
}

public sealed class AccountProfileEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.ProfileAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.UpdateProfileAsync(scope.Client, scope.ProjectId, new UpdateProfileInput(form["name"]), cancellationToken);
}

public sealed class AccountPasswordEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.PasswordAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.ChangePasswordAsync(
            scope.Client,
            new ChangePasswordInput(form.Raw("current"), form.Raw("password"), form.Raw("confirm")),
            cancellationToken);
}

public sealed class AccountResendVerificationEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel)
    : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.ResendVerificationAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.ResendVerificationAsync(scope.Client, scope.User.Email, scope.ProjectId, cancellationToken);
}

public sealed class AccountRevokeSessionEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel)
    : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.RevokeSessionAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.RevokeSessionAsync(scope.Client, form["sessionId"], cancellationToken);
}

public sealed class AccountRevokeOtherSessionsEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel)
    : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.RevokeOtherSessionsAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.RevokeOtherSessionsAsync(scope.Client, cancellationToken);
}

public sealed class AccountLogoutAllEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel)
    : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.LogoutAllAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.LogoutAllAsync(scope.Client, cancellationToken);
}

public sealed class AccountDeleteEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.DeleteAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.DeleteAccountAsync(scope.Client, new DeleteAccountInput(form["confirm"], scope.User.Email), cancellationToken);
}

public sealed class AccountExportEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get($"/app/_/{AccountRoutes.Key}/{AccountRoutes.ExportAction}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await DownloadAsync(user, cancellationToken),
            DashboardAnonymous anonymous => Results.Redirect(DashboardUrls.LoginFor(AccountRoutes.PageUrl(null), anonymous.SessionEnded)),
            DashboardUnavailable unavailable => Results.Problem(DashboardErrorMapper.Map(unavailable.Failure).Message, statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> DownloadAsync(DashboardUser user, CancellationToken cancellationToken)
    {
        return await AccountViewModel.ExportAsync(sdk.ForToken(HttpContext, user.Token), cancellationToken) switch
        {
            AccountExportReady ready => Results.File(AccountViewModel.SerializeExport(ready.Document), "application/json", ready.FileName),
            AccountExportFailed failed => Results.Problem(DashboardErrorMapper.Map(failed.Failure).Message, statusCode: DashboardErrorMapper.Map(failed.Failure).StatusCode),
        };
    }
}
