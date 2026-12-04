using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Keys;

public sealed class KeysTabEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/keys");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, KeysView.Key, scope => ValueTask.FromResult(KeysView.Fragment(scope, timeProvider.GetUtcNow())), cancellationToken);
}

public sealed class KeysStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/keys");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, KeysView.Key, scope => ValueTask.FromResult(live.Stream(
            scope.ProjectId,
            (writer, trigger, ct) => KeysView.RenderAsync(writer, scope, trigger, timeProvider.GetUtcNow(), ct),
            KeysView.Relevant)), cancellationToken);
}

public sealed class CreateApiKeyActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/keys/api-keys/create");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, KeysView.Key, scope => ConsoleActions.WithProject(scope, projectId => CreateAsync(scope, projectId, cancellationToken)), cancellationToken);

    private async ValueTask<DatastarResponse> CreateAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var name = form["name"];
        if (name.Length is 0 or > 100)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Give the API key a name of 1 to 100 characters.", "Name required");
        }

        return await scope.Client.Projects.CreateApiKeyAsync(projectId, name, cancellationToken) switch
        {
            CreatedApiKeyResponse created => Created(scope, created),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private DatastarResponse Created(DashboardTabScope scope, CreatedApiKeyResponse created)
    {
        var reveal = new SecretReveal(
            $"API key '{created.Key.Name}' created",
            "Use this key as a Bearer token from your servers. Keep it out of browsers and source control.",
            "API key",
            created.Secret,
            [new SecretDetail("Key ID", created.Key.Id), new SecretDetail("Prefix", created.Key.Prefix)]);
        return ConsoleActions.Then(
            KeysView.Fragment(scope, timeProvider.GetUtcNow()).Then(reveal.PatchAsync),
            DashboardTones.Ok,
            $"API key '{created.Key.Name}' is ready.",
            "Key created");
    }
}

public sealed class RevokeApiKeyActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/keys/api-keys/revoke");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, KeysView.Key, scope => ConsoleActions.WithProject(scope, projectId => RevokeAsync(scope, projectId, cancellationToken)), cancellationToken);

    private async ValueTask<DatastarResponse> RevokeAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var keyId = form["keyId"];
        if (keyId.Length == 0)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Choose the API key to revoke.", "Key required");
        }

        return await scope.Client.Projects.RevokeApiKeyAsync(projectId, keyId, cancellationToken) switch
        {
            DeletedResponse => ConsoleActions.Then(KeysView.Fragment(scope, timeProvider.GetUtcNow()), DashboardTones.Ok, "The API key was revoked.", "Key revoked"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class CreateOAuthClientActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/keys/oauth/create");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, KeysView.Key, scope => ConsoleActions.WithProject(scope, projectId => CreateAsync(scope, projectId, cancellationToken)), cancellationToken);

    private async ValueTask<DatastarResponse> CreateAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var name = form["name"];
        var redirectUris = KeysView.ParseRedirectUris(form.Raw("redirectUris"));
        if (name.Length is 0 or > 100)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Give the application a name of 1 to 100 characters.", "Name required");
        }

        if (redirectUris.Count == 0)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Add at least one redirect URI.", "Redirect URI required");
        }

        var scopesRequested = ConsoleActions.FormValues(HttpContext, "scopes");
        var isPublic = !string.Equals(form["clientType"], "confidential", StringComparison.Ordinal);
        var outcome = await scope.Client.OAuthClients.CreateOAuthClientAsync(
            projectId,
            name,
            redirectUris,
            scopesRequested.Count > 0 ? string.Join(' ', scopesRequested) : null,
            isPublic,
            cancellationToken);
        return outcome switch
        {
            CreatedOAuthClientResponse created => Created(scope, created),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private DatastarResponse Created(DashboardTabScope scope, CreatedOAuthClientResponse created)
    {
        var fragment = KeysView.Fragment(scope, timeProvider.GetUtcNow());
        if (created.ClientSecret is not { Length: > 0 } secret)
        {
            return ConsoleActions.Then(fragment, DashboardTones.Ok, $"Public client {created.Client.ClientId} is ready. Use PKCE with /oauth/authorize.", "OAuth application created");
        }

        var reveal = new SecretReveal(
            $"OAuth application '{created.Client.Name}' created",
            "Store the client secret on your server and send it to /oauth/token with the client ID.",
            "Client secret",
            secret,
            [new SecretDetail("Client ID", created.Client.ClientId), new SecretDetail("Redirect URIs", string.Join(", ", created.Client.RedirectUris))]);
        return ConsoleActions.Then(fragment.Then(reveal.PatchAsync), DashboardTones.Ok, $"Confidential client {created.Client.ClientId} is ready.", "OAuth application created");
    }
}

public sealed class DeleteOAuthClientActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/keys/oauth/delete");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, KeysView.Key, scope => ConsoleActions.WithProject(scope, projectId => DeleteAsync(scope, projectId, cancellationToken)), cancellationToken);

    private async ValueTask<DatastarResponse> DeleteAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var clientId = form["clientId"];
        if (clientId.Length == 0)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Choose the OAuth application to delete.", "Client required");
        }

        return await scope.Client.OAuthClients.DeleteOAuthClientAsync(projectId, clientId, cancellationToken) switch
        {
            DeletedResponse => ConsoleActions.Then(KeysView.Fragment(scope, timeProvider.GetUtcNow()), DashboardTones.Ok, $"OAuth application {clientId} was deleted.", "Application deleted"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}
