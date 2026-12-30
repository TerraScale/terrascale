using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.ViewModels;

internal static class AppSignInViewModel
{
    private const int MaxRedirects = 10;

    internal static async ValueTask<AppSignInModel> LoadAsync(TerraScaleClient sdk, string projectId, bool hostingEnabled, CancellationToken cancellationToken)
    {
        if (!hostingEnabled)
        {
            return new AppSignInModel(projectId, [], DashboardErrorMapper.Map(new ServiceUnavailable("hosting_disabled", "App hosting is disabled.", null)));
        }

        var apps = await sdk.Apps.ListAsync(projectId, cancellationToken) switch
        {
            HostedReleaseAppList list => new AppsLoad(list.Items, null),
            ApiFailure failure => new AppsLoad([], DashboardErrorMapper.Map(failure)),
        };
        if (apps.Error is not null)
        {
            return new AppSignInModel(projectId, [], apps.Error);
        }

        var loaded = await Task.WhenAll(apps.Items
            .OrderBy(static app => app.Name, StringComparer.Ordinal)
            .Select(app => AppAsync(sdk, projectId, app, cancellationToken)));
        return loaded.FirstOrDefault(static app => app.Error is { NeedsAdminRole: true }) is { Error: { } denied }
            ? new AppSignInModel(projectId, [], denied)
            : new AppSignInModel(projectId, loaded, null);
    }

    internal static async ValueTask<ConsoleCommandOutcome> CreateAsync(TerraScaleClient sdk, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(form);
        var app = form["app"];
        var name = form["name"].Trim();
        var redirects = KeysRoutes.ParseRedirectUris(form.Raw("redirectUris"));
        if (app.Length == 0)
        {
            return new ConsoleInvalid("App required", "Choose the hosted app whose users sign in.");
        }

        if (Problem(name, redirects) is { } problem)
        {
            return problem;
        }

        return await sdk.AppAuth(projectId, app).CreateClientAsync(new CreateAppAuthClientRequest(name, redirects, Scopes(form), BackchannelLogoutUri: form["backchannelLogoutUri"].Trim()), cancellationToken) switch
        {
            AppAuthClientCredentials created => new ConsoleRevealed(
                Reveal($"Sign-in client '{created.Client.Name}' added", created),
                AppSignInModel.FormId,
                DashboardTones.Ok,
                $"'{created.Client.Name}' can sign people in to {app}.",
                "Sign-in client added"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> UpdateAsync(TerraScaleClient sdk, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(form);
        var name = form["name"].Trim();
        var redirects = KeysRoutes.ParseRedirectUris(form.Raw("redirectUris"));
        if (Target(form) is not (string app, string clientId))
        {
            return new ConsoleInvalid("Client required", "Choose the sign-in client to edit.");
        }

        if (Problem(name, redirects) is { } problem)
        {
            return problem;
        }

        return await sdk.AppAuth(projectId, app).UpdateClientAsync(clientId, new UpdateAppAuthClientRequest(name, redirects, Scopes(form), BackchannelLogoutUri: form["backchannelLogoutUri"].Trim()), cancellationToken) switch
        {
            AppAuthClientInfo updated => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"'{updated.Name}' now allows {updated.RedirectUris.Count} redirect {(updated.RedirectUris.Count == 1 ? "URI" : "URIs")}.",
                "Sign-in client updated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> RotateAsync(TerraScaleClient sdk, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(form);
        if (Target(form) is not (string app, string clientId))
        {
            return new ConsoleInvalid("Client required", "Choose the sign-in client whose secret should rotate.");
        }

        var grace = form["grace"] == "1" ? TimeSpan.FromDays(1) : (TimeSpan?)null;
        return await sdk.AppAuth(projectId, app).RotateClientSecretAsync(clientId, grace, cancellationToken) switch
        {
            AppAuthClientCredentials rotated => new ConsoleRevealed(
                Reveal($"Client secret for '{rotated.Client.Name}' rotated", rotated),
                null,
                DashboardTones.Ok,
                grace is null ? $"The previous secret for '{rotated.Client.Name}' no longer works." : $"The previous secret for '{rotated.Client.Name}' keeps working for one day.",
                "Secret rotated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> RotateKeyAsync(TerraScaleClient sdk, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(form);
        var app = form["app"];
        if (app.Length == 0)
        {
            return new ConsoleInvalid("App required", "Choose the app whose signing key should rotate.");
        }

        var retire = form["retire"] == "1";
        return await sdk.AppAuth(projectId, app).RotateSigningKeyAsync(retire, cancellationToken) switch
        {
            AppAuthSigningKeys rotated => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                retire
                    ? $"{app} now signs with a new key. The old key was revoked and the tokens it signed stopped working."
                    : $"{app} now signs with a new key. Tokens signed with the old key keep working for one day.",
                "Signing key rotated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeleteAsync(TerraScaleClient sdk, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(form);
        if (Target(form) is not (string app, string clientId))
        {
            return new ConsoleInvalid("Client required", "Choose the sign-in client to delete.");
        }

        return await sdk.AppAuth(projectId, app).DeleteClientAsync(clientId, cancellationToken) switch
        {
            DeletedAppAuthClient => new ConsoleApplied(null, DashboardTones.Ok, "The sign-in client was deleted and its tokens stopped working.", "Sign-in client deleted"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static async Task<AppSignInApp> AppAsync(TerraScaleClient sdk, string projectId, HostedReleaseAppInfo app, CancellationToken cancellationToken) =>
        await sdk.AppAuth(projectId, app.Name).ListClientsAsync(cancellationToken) switch
        {
            IReadOnlyList<AppAuthClientInfo> clients => new AppSignInApp(app, [.. clients.OrderByDescending(static client => client.CreatedAt)], null),
            ApiFailure failure => new AppSignInApp(app, [], DashboardErrorMapper.Map(failure)),
        };

    private static string[] Scopes(DashboardForm form) =>
        form["offline"] == "1" ? ["openid", "profile", "email", AppSignInModel.OfflineScope] : ["openid", "profile", "email"];

    private static (string App, string ClientId)? Target(DashboardForm form) =>
        form["app"] is { Length: > 0 } app && form["clientId"] is { Length: > 0 } clientId ? (app, clientId) : null;

    private static ConsoleCommandOutcome? Problem(string name, IReadOnlyList<string> redirects)
    {
        if (name.Length is 0 or > AppSignInModel.MaxName)
        {
            return new ConsoleInvalid("Name required", $"Give the client a name of 1 to {AppSignInModel.MaxName} characters.");
        }

        return redirects.Count is 0 or > MaxRedirects
            ? new ConsoleInvalid("Redirect URI required", $"Add 1 to {MaxRedirects} exact redirect URIs.")
            : null;
    }

    private static SecretReveal Reveal(string title, AppAuthClientCredentials credentials) =>
        new(
            title,
            "Point your server's OpenID Connect handler at the issuer above with this client ID and secret. Keep the secret on the server.",
            "Client secret",
            credentials.ClientSecret,
            [
                new SecretDetail("Client ID", credentials.Client.Id),
                new SecretDetail("Issuer", credentials.Client.Issuer),
            ]);

    private sealed record AppsLoad(IReadOnlyList<HostedReleaseAppInfo> Items, DashboardError? Error);
}
