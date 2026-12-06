using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Account;

public sealed record AccountModel(
    DashboardUser User,
    string? ProjectId,
    IReadOnlyList<AccountSession> Sessions,
    MfaStatus? Mfa,
    SocialIdentityList? Social,
    DashboardError? Error,
    DateTimeOffset RenderedAt)
{
    public string ActionUrl(string action) => DashboardTabs.ActionUrl(AccountView.Key, action, ProjectId);

    public int OtherSessions => Sessions.Count(static session => !session.Current);

    public string DeleteGuard =>
        $"(${AccountView.DeleteConfirmSignal} || '').trim().toLowerCase() !== {DashboardJson.JsString(User.Email.Trim().ToLowerInvariant())}";

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([AccountView.Key, User.Info.Id, action, .. keys]);
}

public static class AccountView
{
    public const string Key = "account";
    public const string DeleteConfirmSignal = "_deleteConfirm";
    public const string PasswordFormId = "account-password-form";
    public const int MinPasswordLength = 8;
    public const int MaxPasswordLength = 256;
    public const int MaxNameLength = 100;

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "sessions", "users", "user_mfa", "social_accounts" };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
            && live.Collection is { } collection
            && Collections.Contains(collection);
    }

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DateTimeOffset now,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var listedTask = scope.Client.Auth.ListSessionsAsync(cancellationToken);
        var mfaTask = scope.Client.Auth.GetMfaStatusAsync(cancellationToken);
        var socialTask = scope.Client.Auth.ListSocialIdentitiesAsync(cancellationToken);
        await Task.WhenAll(listedTask, mfaTask, socialTask);
        var listed = await listedTask;
        var mfa = await mfaTask switch
        {
            MfaStatus status => status,
            ApiFailure => null,
        };
        var social = await socialTask switch
        {
            SocialIdentityList identities => identities,
            ApiFailure => null,
        };
        var model = listed switch
        {
            IReadOnlyList<AccountSession> sessions => new AccountModel(
                scope.User,
                scope.ProjectId,
                [.. sessions.OrderByDescending(static session => session.Current).ThenByDescending(static session => session.CreatedAt)],
                mfa,
                social,
                actionError,
                now),
            ApiFailure failure => new AccountModel(scope.User, scope.ProjectId, [], mfa, social, actionError ?? DashboardErrorMapper.Map(failure), now),
        };
        await DashboardResponses.PatchTabAsync<AccountTab>(writer, DashboardResponses.Parameters((nameof(AccountTab.Model), model)), cancellationToken);
    }

    public static WorkspaceRender For(DashboardTabScope scope, TimeProvider timeProvider) =>
        (writer, error, cancellationToken) => RenderAsync(writer, scope, timeProvider.GetUtcNow(), error, cancellationToken);
}
