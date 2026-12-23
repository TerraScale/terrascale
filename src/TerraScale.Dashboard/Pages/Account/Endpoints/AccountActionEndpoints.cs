using System.Text.Encodings.Web;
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
            AccountMutated sent when ActionPath == AccountRoutes.ResendVerificationAction => DashboardResponses.Toast(DashboardTones.Ok, sent.Message, sent.Title),
            AccountMutated mutated => PatchMutated(scope, mutated),
            AccountIdentityUpdated updated => PatchIdentity(scope, updated),
            AccountRedirected redirected => Redirect(redirected),
            AccountMfaSetupOpened opened => DatastarResults.Stream((writer, ct) => AccountRenderer.PatchMfaSetupAsync(writer, opened.Modal, ct)),
            AccountMfaRecoveryOpened opened => DatastarResults.Stream((writer, ct) => RenderAndOpenRecoveryAsync(writer, scope, opened.Modal, ct)),
            AccountValidationFailed invalid when ActionPath == AccountRoutes.MfaConfirmAction =>
                DashboardErrorMapper.Banner(new ValidationFailed(ApiErrorCodes.InvalidMfaCode, invalid.Message), "#ts-mfa-confirm-error"),
            AccountValidationFailed invalid when ActionPath == AccountRoutes.PasswordAction =>
                PatchInlineError(new DashboardError("Check the details", invalid.Message, StatusCodes.Status400BadRequest, DashboardTones.Warn, "validation_error"), "#account-password-error"),
            AccountValidationFailed invalid when CodeField is { } field => PatchFieldError($"{field}-code", invalid.Message),
            AccountValidationFailed invalid => WorkspaceResponses.Invalid(invalid.Message),
            AccountApiFailed failed when ActionPath == AccountRoutes.MfaConfirmAction =>
                DashboardErrorMapper.Banner(failed.Failure, "#ts-mfa-confirm-error"),
            AccountApiFailed failed when ActionPath == AccountRoutes.PasswordAction =>
                PatchInlineError(DashboardErrorMapper.Map(failed.Failure), "#account-password-error"),
            AccountApiFailed failed when ActionPath == AccountRoutes.ProfileAction =>
                DashboardErrorMapper.Toast(failed.Failure),
            AccountApiFailed failed when CodeField is { } field && FieldOf(failed.Failure, field) is { } target =>
                PatchFieldError(target, DashboardErrorMapper.Map(failed.Failure).Message),
            AccountApiFailed failed => failed.RefreshTab
                ? WorkspaceResponses.Failure(failed.Failure, AccountRenderer.For(viewModel, scope))
                : DashboardErrorMapper.Toast(failed.Failure),
            AccountRevokePartlyFailed partly => PartlyRevoked(scope, partly),
            AccountStepUpRefused refused => PatchInlineError(refused.Error, $"#account-{refused.Section}-error"),
            AccountDownloadReady download => DatastarResults.Stream(async (writer, ct) =>
            {
                await writer.PatchElementsAsync(string.Empty, $"#account-{AccountRoutes.ExportSection}-error", DatastarPatchMode.Inner, ct);
                await writer.ExecuteScriptAsync(AccountStepUpViewModel.DownloadScript(download), autoRemove: true, ct);
                await DashboardResponses.ResetFormAsync(writer, AccountRoutes.ExportFormId, ct);
            }),
        };
    }

    protected abstract ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken);

    private string? CodeField => ActionPath switch
    {
        AccountRoutes.MfaDisableAction => "account-mfa-disable",
        AccountRoutes.MfaRegenerateAction => "account-mfa-regen",
        _ => null,
    };

    private static string? FieldOf(ApiFailure failure, string prefix) => DashboardErrorMapper.Map(failure).Code switch
    {
        ApiErrorCodes.InvalidMfaCode => $"{prefix}-code",
        ApiErrorCodes.InvalidCredentials or DashboardErrorMapper.InvalidPassword => $"{prefix}-password",
        _ => null,
    };

    private static DatastarResponse PatchFieldError(string field, string message) =>
        DatastarResults.Stream((writer, ct) => writer.PatchComponentAsync<FieldErrorSlot>(
            DashboardResponses.Parameters((nameof(FieldErrorSlot.For), field), (nameof(FieldErrorSlot.Message), message)),
            $"#{field}-error",
            DatastarPatchMode.Outer,
            ct));

    private static DatastarResponse PatchInlineError(DashboardError error, string selector) =>
        DatastarResults.Stream(async (writer, ct) =>
        {
            await writer.PatchComponentAsync<ErrorBanner>(
                DashboardResponses.Parameters((nameof(ErrorBanner.Error), error)),
                selector,
                DatastarPatchMode.Inner,
                ct);
            await DashboardResponses.PatchToastAsync(writer, error.Tone, error.Message, error.Title, ct);
        });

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

    private DatastarResponse PatchIdentity(DashboardTabScope scope, AccountIdentityUpdated updated)
    {
        var user = scope.User with { Info = updated.Info };
        return WorkspaceResponses.Success(
            updated.Title,
            updated.Message,
            async (writer, error, ct) =>
            {
                await AccountRenderer.RenderAsync(viewModel, writer, scope with { User = user }, error, null, ct);
                await writer.PatchElementsAsync(HtmlEncoder.Default.Encode(user.Initials), ".ts-user-menu .ts-avatar", DatastarPatchMode.Inner, ct);
                await writer.PatchElementsAsync(HtmlEncoder.Default.Encode(user.DisplayName), ".ts-user-menu .ts-user-name", DatastarPatchMode.Inner, ct);
                await writer.PatchElementsAsync(HtmlEncoder.Default.Encode(user.Email), ".ts-user-menu .ts-user-email", DatastarPatchMode.Inner, ct);
            },
            updated.ResetFormId);
    }

    private DatastarResponse PatchMutated(DashboardTabScope scope, AccountMutated mutated) =>
        WorkspaceResponses.Success(
            mutated.Title,
            mutated.Message,
            mutated.CloseMfaSetup
                ? (writer, error, ct) => RenderAndCloseMfaSetupAsync(writer, scope, error, ct)
                : (writer, error, ct) => AccountRenderer.RenderAsync(viewModel, writer, scope, error, null, ct, mutated.OpenEmailChangeConfirm),
            mutated.ResetFormId);

    private async ValueTask RenderAndCloseMfaSetupAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardError? error,
        CancellationToken cancellationToken)
    {
        await AccountRenderer.RenderAsync(viewModel, writer, scope, error, null, cancellationToken);
        await AccountRenderer.CloseMfaSetupAsync(writer, cancellationToken);
    }

    private async ValueTask RenderAndOpenRecoveryAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        MfaRecoveryModalModel modal,
        CancellationToken cancellationToken)
    {
        await AccountRenderer.PatchMfaRecoveryAsync(writer, modal, cancellationToken);
        await DashboardResponses.ResetFormAsync(writer, AccountRoutes.MfaRegenerateFormId, cancellationToken);
        await AccountRenderer.RenderAsync(viewModel, writer, scope, null, null, cancellationToken);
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
        AccountViewModel.UpdateProfileAsync(scope.Client, new UpdateProfileInput(form["name"]), cancellationToken);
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
        AccountStepUpViewModel.DeleteAccountAsync(scope.Client, new DeleteAccountInput(form["confirm"], scope.User.Email, StepUp(form)), cancellationToken);

    internal static StepUpInput StepUp(DashboardForm form) => new(form.Raw("password"), form.Raw("code"));
}

public sealed class AccountExportEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.ExportAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountStepUpViewModel.ExportAsync(scope.Client, AccountDeleteEndpoint.StepUp(form), cancellationToken);
}

public sealed class AccountEmailChangeEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.EmailChangeAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountStepUpViewModel.RequestEmailChangeAsync(
            scope.Client,
            new RequestEmailChangeInput(form["newEmail"], AccountDeleteEndpoint.StepUp(form)),
            cancellationToken);
}

public sealed class AccountEmailChangeConfirmEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.EmailChangeConfirmAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.ConfirmEmailChangeAsync(scope.Client, scope.User.Info, form["code"], cancellationToken);
}

public sealed class AccountPasskeyRenameEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.PasskeyRenameAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.RenamePasskeyAsync(scope.Client, new RenamePasskeyInput(form["passkeyId"], form["name"]), cancellationToken);
}

public sealed class AccountPasskeyDeleteEndpoint(DashboardTabScopes scopes, AccountViewModel viewModel) : AccountActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => AccountRoutes.PasskeyDeleteAction;

    protected override ValueTask<AccountCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AccountViewModel.DeletePasskeyAsync(scope.Client, form["passkeyId"], cancellationToken);
}
