using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Account;

public static class AccountMfaView
{
    public const string SetupAction = "mfa/setup";
    public const string ConfirmAction = "mfa/confirm";
    public const string DisableAction = "mfa/disable";
    public const string ExportAction = "export";
    public const string SetupModalId = "ts-mfa-setup";
    public const string ConfirmFormId = "account-mfa-confirm-form";
    public const string DisableFormId = "account-mfa-disable-form";
    public const string ExportFileName = "terrascale-account-export.json";

    public static string ExportUrl { get; } = DashboardTabs.ActionUrl(AccountView.Key, ExportAction, null);

    public static ValueTask PatchSetupAsync(DatastarWriter writer, MfaSetup setup, MfaSetupLinks links, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchComponentAsync<MfaSetupModal>(
            DashboardResponses.Parameters(
                (nameof(MfaSetupModal.Setup), setup),
                (nameof(MfaSetupModal.ConfirmUrl), links.ConfirmUrl),
                (nameof(MfaSetupModal.Busy), links.Busy)),
            DashboardTabs.ModalSelector,
            DatastarPatchMode.Inner,
            cancellationToken);
    }

    public static ValueTask CloseSetupAsync(DatastarWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.ExecuteScriptAsync($"document.getElementById({DashboardJson.JsString(SetupModalId)})?.remove();", autoRemove: true, cancellationToken);
    }
}

public sealed record MfaSetupLinks(string ConfirmUrl, string Busy);

public sealed class AccountMfaSetupEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => AccountMfaView.SetupAction;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var setup = await scope.Client.Auth.SetupMfaAsync(cancellationToken);
        return setup switch
        {
            MfaSetup pending => DatastarResults.Stream((writer, ct) => AccountMfaView.PatchSetupAsync(
                writer,
                pending,
                new MfaSetupLinks(
                    DashboardTabs.ActionUrl(AccountView.Key, AccountMfaView.ConfirmAction, scope.ProjectId),
                    DashboardBusy.Signal([AccountView.Key, scope.User.Id, "mfa-confirm"])),
                ct)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, AccountView.For(scope, timeProvider)),
        };
    }
}

public sealed class AccountMfaConfirmEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => AccountMfaView.ConfirmAction;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var code = form["code"].Trim();
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
        {
            return WorkspaceResponses.Invalid("Enter the 6-digit code from your authenticator app.");
        }

        var confirmed = await scope.Client.Auth.ConfirmMfaAsync(code, cancellationToken);
        return confirmed switch
        {
            MfaConfirmation => WorkspaceResponses.Success(
                "Two-factor enabled",
                "Sign-in now requires a code from your authenticator app or a recovery code.",
                (writer, error, ct) => RenderAndCloseAsync(writer, scope, error, ct)),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private async ValueTask RenderAndCloseAsync(DatastarWriter writer, DashboardTabScope scope, DashboardError? error, CancellationToken cancellationToken)
    {
        await AccountMfaView.CloseSetupAsync(writer, cancellationToken);
        await AccountView.For(scope, timeProvider)(writer, error, cancellationToken);
    }
}

public sealed class AccountMfaDisableEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => AccountView.Key;

    protected override string ActionPath => AccountMfaView.DisableAction;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var code = form["code"].Trim();
        if (code.Length == 0)
        {
            return WorkspaceResponses.Invalid("Enter an authenticator code or a recovery code.");
        }

        var password = form.Raw("password");
        var disabled = await scope.Client.Auth.DisableMfaAsync(password.Length == 0 ? null : password, code, cancellationToken);
        return disabled switch
        {
            MfaDisabled => WorkspaceResponses.Success(
                "Two-factor disabled",
                "Sign-in no longer asks for an authenticator code.",
                AccountView.For(scope, timeProvider),
                AccountMfaView.DisableFormId),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class AccountExportEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get($"/app/_/{AccountView.Key}/{AccountMfaView.ExportAction}");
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
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(DashboardTabs.PageUrl(AccountView.Key, null))),
            DashboardUnavailable unavailable => Results.Problem(DashboardErrorMapper.Map(unavailable.Failure).Message, statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> DownloadAsync(DashboardUser user, CancellationToken cancellationToken)
    {
        var exported = await sdk.ForToken(HttpContext, user.Token).Auth.ExportAccountDataAsync(cancellationToken);
        return exported switch
        {
            AccountDataExport document => Results.File(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(document, WorkspaceJson.Pretty),
                "application/json",
                AccountMfaView.ExportFileName),
            ApiFailure failure => Results.Problem(DashboardErrorMapper.Map(failure).Message, statusCode: DashboardErrorMapper.Map(failure).StatusCode),
        };
    }
}
