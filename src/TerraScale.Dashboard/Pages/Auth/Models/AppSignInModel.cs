using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.Models;

public sealed record AppSignInApp(HostedAppInfo App, IReadOnlyList<AppAuthClientInfo> Clients, DashboardError? Error)
{
    public string Issuer => Clients.Count > 0 ? Clients[0].Issuer : App.Url.TrimEnd('/') + "/_auth";

    public string Discovery => Issuer + "/.well-known/openid-configuration";
}

public sealed record AppSignInModel(string ProjectId, IReadOnlyList<AppSignInApp> Apps, DashboardError? Error)
{
    public const string FormId = "auth-app-sign-in-form";
    public const string CreateAction = "app-sign-in/create";
    public const string UpdateAction = "app-sign-in/update";
    public const string RotateAction = "app-sign-in/rotate-secret";
    public const string DeleteAction = "app-sign-in/delete";
    public const string RotateKeyAction = "app-sign-in/rotate-key";
    public const int MaxName = 80;
    public const string OfflineScope = "offline_access";

    public int ClientCount => Apps.Sum(static app => app.Clients.Count);

    public string Url(string action) => AuthSections.ActionUrl(action, ProjectId, AuthSections.AppSignIn);

    public string Busy(string action, string app, string clientId) =>
        DashboardBusy.Signal(AuthSections.Tab, ProjectId, action, $"{app}-{clientId}");

    public static string Lifetime(int seconds) =>
        seconds % 86400 == 0 ? $"{seconds / 86400} d" : seconds % 3600 == 0 ? $"{seconds / 3600} h" : $"{seconds / 60} min";

    public static string EditFormId(string app, string clientId) => $"auth-app-sign-in-edit-{app}-{clientId}";
}
