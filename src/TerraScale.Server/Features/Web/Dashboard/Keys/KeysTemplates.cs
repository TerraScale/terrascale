using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Keys;

internal readonly record struct KeysToast(string Kind, string Message);

internal sealed record KeysReveal(CreatedApiKeyResponse? ApiKey, CreatedOAuthClient? OAuthClient)
{
    public static KeysReveal None { get; } = new(null, null);
}

internal sealed record KeysScreen(string Html, string SignalsJson, bool ResetKeyForm, bool ResetOAuthForm, KeysToast? Toast);

internal readonly record struct KeysLoginRedirect(string Reason);

internal readonly union KeysResponse(KeysScreen, KeysLoginRedirect);

internal readonly record struct KeysScopeFailure(string Message);

internal readonly union KeysScopeOutcome(ProjectInfo, UnauthorizedCaller, KeysScopeFailure);

internal sealed record KeysSignals(
    string ActiveProjectId,
    string NewKeyName,
    string OAuthName,
    string OAuthRedirectUris,
    string OAuthScopes);

internal readonly union KeysSignalsOutcome(KeysSignals, InvalidSignalPayload);

internal static class KeysWorkspace
{
    public const string LoginPath = "/login";

    public static IResult ToResult(KeysResponse response) =>
        DatastarSse.Stream((sse, cancellationToken) => response switch
        {
            KeysScreen screen => SendAsync(sse, screen, cancellationToken),
            KeysLoginRedirect => DatastarSse.RedirectAsync(sse, LoginPath, cancellationToken),
        });

    public static async ValueTask<KeysSignalsOutcome> ReadSignalsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var outcome = await WebSignals.ReadDocumentAsync(context, cancellationToken);
        return outcome switch
        {
            JsonDocument document => ExtractSignals(document),
            InvalidSignalPayload invalid => invalid,
        };
    }

    public static async ValueTask<KeysScopeOutcome> ResolveScopeAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        AuthenticatedUser user,
        string signalProjectId,
        bool allowFallback,
        CancellationToken cancellationToken)
    {
        var queryProjectId = WebSession.QueryValue(context, "projectId").Trim();
        var requested = queryProjectId.Length > 0 ? queryProjectId : signalProjectId;
        if (requested.Length > 0)
        {
            return await AuthorizeAsync(auth, context, requested, cancellationToken);
        }

        if (!allowFallback)
        {
            return new KeysScopeFailure("Select a project before managing credentials.");
        }

        var projects = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        return projects switch
        {
            IReadOnlyList<ProjectInfo> list when list.Count > 0 => await AuthorizeAsync(auth, context, list[0].Id, cancellationToken),
            IReadOnlyList<ProjectInfo> => new KeysScopeFailure("Create a project to issue API keys and OAuth clients."),
            SystemStorageError error => new KeysScopeFailure(error.Message),
        };
    }

    public static async ValueTask<KeysScreen> LoadScreenAsync(
        SystemStore systemStore,
        DocumentEngine engine,
        ProjectInfo project,
        KeysReveal reveal,
        KeysToast? toast,
        bool resetKeyForm,
        bool resetOAuthForm,
        CancellationToken cancellationToken)
    {
        var keys = await systemStore.ListApiKeysAsync(project.Id, cancellationToken);
        var clients = await OAuthClientStore.ListAsync(engine, project.Id, cancellationToken);
        var keysCard = KeysTemplates.RenderApiKeysCard(project, keys, reveal.ApiKey);
        var clientsCard = KeysTemplates.RenderOAuthCard(project, clients, reveal.OAuthClient);
        var html = KeysTemplates.RenderWorkspace(project, keysCard, clientsCard);
        var signals = $"{{\"activeTab\":\"keys\",\"activeProjectId\":{WebHtml.JsString(project.Id)}}}";
        return new KeysScreen(html, signals, resetKeyForm, resetOAuthForm, toast);
    }

    public static KeysScreen FailureScreen(KeysScopeFailure failure, KeysToast? toast) =>
        new(KeysTemplates.RenderUnscoped(failure.Message), "{\"activeTab\":\"keys\"}", false, false, toast);

    private static async ValueTask<KeysScopeOutcome> AuthorizeAsync(
        RequestAuth auth,
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted => granted.Project,
            AccessDenied { StatusCode: StatusCodes.Status401Unauthorized } denied => new UnauthorizedCaller(denied.Error.Message),
            AccessDenied denied => new KeysScopeFailure(denied.Error.Message),
        };
    }

    private static KeysSignals ExtractSignals(JsonDocument document)
    {
        using (document)
        {
            var root = document.RootElement;
            return new KeysSignals(
                WebSignals.GetString(root, "activeProjectId"),
                WebSignals.GetString(root, "newKeyName"),
                WebSignals.GetString(root, "oauthName"),
                WebSignals.GetString(root, "oauthRedirectUris"),
                WebSignals.GetString(root, "oauthScopes"));
        }
    }

    private static async Task SendAsync(SseClient sse, KeysScreen screen, CancellationToken cancellationToken)
    {
        await DatastarSse.PatchSignalsAsync(
            sse,
            "{\"newKeyName\":\"\"}",
            onlyIfMissing: !screen.ResetKeyForm,
            cancellationToken: cancellationToken);
        await DatastarSse.PatchSignalsAsync(
            sse,
            $"{{\"oauthName\":\"\",\"oauthRedirectUris\":\"\",\"oauthScopes\":{WebHtml.JsString(OAuthClientStore.DefaultScopes)}}}",
            onlyIfMissing: !screen.ResetOAuthForm,
            cancellationToken: cancellationToken);
        await DatastarSse.PatchSignalsAsync(sse, screen.SignalsJson, cancellationToken: cancellationToken);
        await DatastarSse.PatchElementsAsync(sse, screen.Html, cancellationToken: cancellationToken);
        if (screen.Toast is { } toast)
        {
            await DatastarSse.PatchToastAsync(sse, toast.Kind, toast.Message, cancellationToken);
        }
    }
}

internal static class KeysTemplates
{
    public static string RenderWorkspace(ProjectInfo project, string keysCard, string clientsCard) =>
        $"""
        <main id="workspace-main" class="workspace">
        <header class="workspace-header">
        <div class="stack-sm">
        <h1 class="workspace-title">API Keys &amp; OAuth</h1>
        <span class="muted">Credentials for project <span class="mono">{WebHtml.Enc(project.Name)}</span></span>
        </div>
        </header>
        <div class="workspace-body">
        <div class="stack-lg">
        {keysCard}
        {clientsCard}
        </div>
        </div>
        </main>
        """;

    public static string RenderUnscoped(string message) =>
        $"""
        <main id="workspace-main" class="workspace">
        <header class="workspace-header">
        <h1 class="workspace-title">API Keys &amp; OAuth</h1>
        </header>
        <div class="workspace-body">
        <div class="empty-state">
        <h3>No project selected</h3>
        <p class="muted">{WebHtml.Enc(message)}</p>
        </div>
        </div>
        </main>
        """;

    public static string RenderApiKeysCard(ProjectInfo project, ApiKeyListOutcome keys, CreatedApiKeyResponse? created)
    {
        var createAction = WebHtml.Enc($"@post({Js($"/app/_/keys?{ProjectQuery(project)}")})");
        var body = keys switch
        {
            IReadOnlyList<ApiKeyInfo> items => RenderKeysTable(project, items),
            SystemStorageError error => RenderAlert($"API keys are unavailable: {error.Message}"),
        };
        var reveal = created is { } fresh ? RenderKeySecret(fresh) : string.Empty;
        return $"""
            <section class="card">
            <div class="card-header">
            <div>
            <h2 class="card-title">Project API keys</h2>
            <p class="card-sub">Server-side keys act as this project. Send them as <span class="mono">Authorization: Bearer &lt;key&gt;</span>.</p>
            </div>
            </div>
            <form class="inline-form" data-on:submit__prevent="{createAction}">
            <label class="field">
            <span class="field-label">Key name</span>
            <input class="input" type="text" data-bind:new-key-name placeholder="production-backend" maxlength="80" autocomplete="off" required />
            </label>
            <button type="submit" class="btn btn-primary">Create key</button>
            </form>
            {reveal}
            {body}
            </section>
            """;
    }

    public static string RenderOAuthCard(ProjectInfo project, OAuthClientListOutcome clients, CreatedOAuthClient? created)
    {
        var createAction = WebHtml.Enc($"@post({Js($"/app/_/oauth-clients?{ProjectQuery(project)}")})");
        var body = clients switch
        {
            IReadOnlyList<OAuthClientInfo> items => RenderClientsTable(project, items),
            OAuthClientStorageError error => RenderAlert($"OAuth clients are unavailable: {error.Message}"),
        };
        var reveal = created is { } fresh ? RenderClientSecret(fresh) : string.Empty;
        return $"""
            <section class="card">
            <div class="card-header">
            <div>
            <h2 class="card-title">OAuth 2.0 clients</h2>
            <p class="card-sub">Let third-party apps sign users in with the authorization code flow.</p>
            </div>
            </div>
            <form class="stack" data-on:submit__prevent="{createAction}">
            <div class="form-grid-2">
            <label class="field">
            <span class="field-label">Application name</span>
            <input class="input" type="text" data-bind:oauth-name placeholder="My web app" maxlength="80" autocomplete="off" required />
            </label>
            <label class="field">
            <span class="field-label">Scopes</span>
            <input class="input" type="text" data-bind:oauth-scopes placeholder="{WebHtml.Enc(OAuthClientStore.DefaultScopes)}" autocomplete="off" />
            <span class="field-hint">Space or comma separated. Defaults to {WebHtml.Enc(OAuthClientStore.DefaultScopes)}.</span>
            </label>
            </div>
            <label class="field">
            <span class="field-label">Redirect URIs</span>
            <textarea class="textarea mono" rows="3" data-bind:oauth-redirect-uris placeholder="https://app.example.com/callback" required></textarea>
            <span class="field-hint">One per line or comma separated. Absolute http:// or https:// URIs only.</span>
            </label>
            <div class="row">
            <button type="submit" class="btn btn-primary">Create OAuth client</button>
            </div>
            </form>
            {reveal}
            {body}
            </section>
            """;
    }

    private static string RenderKeysTable(ProjectInfo project, IReadOnlyList<ApiKeyInfo> keys)
    {
        if (keys.Count == 0)
        {
            return """
                <div class="empty-state">
                <h3>No API keys</h3>
                <p class="muted">Create a key to call the TerraScale API from your servers.</p>
                </div>
                """;
        }

        var rows = new StringBuilder();
        foreach (var key in keys)
        {
            var revoke = WebHtml.Enc(
                $"confirm({WebHtml.JsString($"Revoke API key '{key.Name}'? Apps using it stop working immediately.")}) && "
                + $"@delete({Js($"/app/_/keys/{WebHtml.Url(key.Id)}?{ProjectQuery(project)}")})");
            rows.Append("<tr>")
                .Append(CultureInfo.InvariantCulture, $"<td>{WebHtml.Enc(key.Name)}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td class=\"mono\">{WebHtml.Enc(key.Prefix)}&hellip;</td>")
                .Append(CultureInfo.InvariantCulture, $"<td class=\"muted\">{WebHtml.Enc(WebHtml.FormatDate(key.CreatedAt))}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td><button type=\"button\" class=\"btn btn-danger btn-sm\" data-on:click=\"{revoke}\">Revoke</button></td>")
                .Append("</tr>\n");
        }

        return $"""
            <div class="table-wrap">
            <table class="table">
            <thead>
            <tr><th>Name</th><th>Prefix</th><th>Created</th><th>Actions</th></tr>
            </thead>
            <tbody>
            {rows}</tbody>
            </table>
            </div>
            """;
    }

    private static string RenderClientsTable(ProjectInfo project, IReadOnlyList<OAuthClientInfo> clients)
    {
        if (clients.Count == 0)
        {
            return """
                <div class="empty-state">
                <h3>No OAuth clients</h3>
                <p class="muted">Register an application to start the OAuth 2.0 authorization code flow.</p>
                </div>
                """;
        }

        var rows = new StringBuilder();
        foreach (var client in clients)
        {
            var redirects = OAuthClientStore.SplitRedirectUris(client.RedirectUris);
            var uriList = new StringBuilder();
            foreach (var uri in redirects)
            {
                uriList.Append(CultureInfo.InvariantCulture, $"<div class=\"mono truncate\" title=\"{WebHtml.Enc(uri)}\">{WebHtml.Enc(uri)}</div>");
            }

            var firstRedirect = redirects.Count > 0 ? redirects[0] : string.Empty;
            var consent = $"/oauth/consent?client_id={WebHtml.Url(client.ClientId)}&redirect_uri={WebHtml.Url(firstRedirect)}"
                + $"&scope={WebHtml.Url(client.Scopes)}&response_type=code";
            var delete = WebHtml.Enc(
                $"confirm({WebHtml.JsString($"Delete OAuth client '{client.Name}'? Its credentials stop working immediately.")}) && "
                + $"@delete({Js($"/app/_/oauth-clients/{WebHtml.Url(client.Id)}?{ProjectQuery(project)}")})");
            rows.Append("<tr>")
                .Append(CultureInfo.InvariantCulture, $"<td>{WebHtml.Enc(client.Name)}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td class=\"mono\">{WebHtml.Enc(client.ClientId)}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td class=\"mono\">{WebHtml.Enc(client.SecretPrefix)}&hellip;</td>")
                .Append(CultureInfo.InvariantCulture, $"<td>{uriList}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td class=\"mono\">{WebHtml.Enc(client.Scopes)}</td>")
                .Append("<td><div class=\"row\">")
                .Append(CultureInfo.InvariantCulture, $"<a class=\"btn btn-ghost btn-sm\" href=\"{WebHtml.Enc(consent)}\" target=\"_blank\" rel=\"noopener\">Consent preview</a>")
                .Append(CultureInfo.InvariantCulture, $"<button type=\"button\" class=\"btn btn-danger btn-sm\" data-on:click=\"{delete}\">Delete</button>")
                .Append("</div></td></tr>\n");
        }

        return $"""
            <div class="table-wrap">
            <table class="table">
            <thead>
            <tr><th>Name</th><th>Client ID</th><th>Secret</th><th>Redirect URIs</th><th>Scopes</th><th>Actions</th></tr>
            </thead>
            <tbody>
            {rows}</tbody>
            </table>
            </div>
            """;
    }

    private static string RenderKeySecret(CreatedApiKeyResponse created) =>
        $"""
        <div class="secret-box" role="status">
        <div class="row-between">
        <strong>API key &ldquo;{WebHtml.Enc(created.Key.Name)}&rdquo; created</strong>
        <span class="badge badge-warn">Shown once — copy now</span>
        </div>
        <code>{WebHtml.Enc(created.Secret)}</code>
        <div class="row">
        {CopyButton(created.Secret, "Copy key")}
        <span class="field-hint">This secret is never shown again. Store it in your secret manager.</span>
        </div>
        </div>
        """;

    private static string RenderClientSecret(CreatedOAuthClient created) =>
        $"""
        <div class="secret-box" role="status">
        <div class="row-between">
        <strong>OAuth client &ldquo;{WebHtml.Enc(created.Client.Name)}&rdquo; created</strong>
        <span class="badge badge-warn">Shown once — copy now</span>
        </div>
        <span class="field-label">Client ID</span>
        <code>{WebHtml.Enc(created.Client.ClientId)}</code>
        <span class="field-label">Client secret</span>
        <code>{WebHtml.Enc(created.ClientSecret)}</code>
        <div class="row">
        {CopyButton(created.Client.ClientId, "Copy client ID")}
        {CopyButton(created.ClientSecret, "Copy client secret")}
        <span class="field-hint">The client secret is never shown again.</span>
        </div>
        </div>
        """;

    private static string CopyButton(string value, string label) =>
        $"<button type=\"button\" class=\"btn btn-secondary btn-sm\" data-on:click=\"{WebHtml.Enc($"navigator.clipboard.writeText({WebHtml.JsString(value)})")}\">{WebHtml.Enc(label)}</button>";

    private static string RenderAlert(string message) =>
        $"<div class=\"alert alert-error\" role=\"alert\">{WebHtml.Enc(message)}</div>";

    private static string ProjectQuery(ProjectInfo project) => $"projectId={WebHtml.Url(project.Id)}";

    private static string Js(string url) => $"'{url}'";
}
