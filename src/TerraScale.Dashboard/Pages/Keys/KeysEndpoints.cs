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
        scopes.RespondStreamAsync(HttpContext, KeysView.Key, scope => ValueTask.FromResult(live.Stream(
            scope,
            (writer, trigger, ct) => KeysView.RenderAsync(writer, scope, trigger, timeProvider.GetUtcNow(), ct),
            KeysView.Relevant)), cancellationToken);
}

public abstract class KeysActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    protected abstract string ActionPath { get; }

    protected TimeProvider Clock => timeProvider;

    public override void Configure()
    {
        Post($"/app/_/keys/{ActionPath}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            KeysView.Key,
            scope => ConsoleActions.WithProject(scope, projectId => RunAsync(scope, projectId, cancellationToken)),
            cancellationToken);

    protected abstract ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken);

    protected DatastarResponse Fragment(DashboardTabScope scope) => KeysView.Fragment(scope, timeProvider.GetUtcNow());

    protected DatastarResponse Done(DashboardTabScope scope, string message, string title) =>
        ConsoleActions.Then(Fragment(scope), DashboardTones.Ok, message, title);

    protected DatastarResponse Reveal(DashboardTabScope scope, SecretReveal reveal, string message, string title, string? resetFormId = null)
    {
        var fragment = Fragment(scope).Then(reveal.PatchAsync);
        return ConsoleActions.Then(resetFormId is { Length: > 0 } formId ? DashboardResponses.ThenReset(fragment, formId) : fragment, DashboardTones.Ok, message, title);
    }

    protected static DatastarResponse Invalid(string message, string title) => DashboardResponses.Toast(DashboardTones.Warn, message, title);

    private async ValueTask<DatastarResponse> RunAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        return await ExecuteAsync(scope, projectId, form, cancellationToken);
    }
}

public sealed class CreateApiKeyActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : KeysActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "api-keys/create";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var name = form["name"];
        if (name.Length is 0 or > KeysView.MaxNameLength)
        {
            return Invalid($"Give the API key a name of 1 to {KeysView.MaxNameLength} characters.", "Name required");
        }

        var scopesRequested = ConsoleActions.FormValues(HttpContext, "scopes").Where(value => KeysView.ApiKeyScopeOptions.Contains(value, StringComparer.Ordinal)).ToArray();
        if (!KeysView.TryExpiry(form["expiresInDays"], Clock.GetUtcNow(), out var expiresAt))
        {
            return Invalid("Choose one of the listed expiry options.", "Expiry not supported");
        }

        var outcome = await scope.Client.Projects.CreateApiKeyAsync(
            projectId,
            name,
            scopesRequested.Length > 0 ? scopesRequested : null,
            expiresAt,
            cancellationToken);
        return outcome switch
        {
            CreatedApiKeyResponse created => Reveal(
                scope,
                KeysView.ApiKeyReveal($"API key '{created.Key.Name}' created", created),
                $"API key '{created.Key.Name}' is ready.",
                "Key created",
                KeysView.ApiKeyFormId),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class RotateApiKeyActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : KeysActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "api-keys/rotate";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var keyId = form["keyId"];
        if (keyId.Length == 0)
        {
            return Invalid("Choose the API key to rotate.", "Key required");
        }

        return await scope.Client.Projects.RotateApiKeyAsync(projectId, keyId, cancellationToken) switch
        {
            CreatedApiKeyResponse rotated => Reveal(
                scope,
                KeysView.ApiKeyReveal($"API key '{rotated.Key.Name}' rotated", rotated),
                $"The old secret for '{rotated.Key.Name}' no longer works.",
                "Key rotated"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class RevokeApiKeyActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : KeysActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "api-keys/revoke";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var keyId = form["keyId"];
        if (keyId.Length == 0)
        {
            return Invalid("Choose the API key to revoke.", "Key required");
        }

        return await scope.Client.Projects.RevokeApiKeyAsync(projectId, keyId, cancellationToken) switch
        {
            DeletedResponse => Done(scope, "The API key was revoked.", "Key revoked"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class CreateOAuthClientActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : KeysActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "oauth/create";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var name = form["name"];
        var redirectUris = KeysView.ParseRedirectUris(form.Raw("redirectUris"));
        if (name.Length is 0 or > KeysView.MaxNameLength)
        {
            return Invalid($"Give the application a name of 1 to {KeysView.MaxNameLength} characters.", "Name required");
        }

        if (redirectUris.Count == 0)
        {
            return Invalid("Add at least one redirect URI.", "Redirect URI required");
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
        if (created.ClientSecret is not { Length: > 0 } secret)
        {
            return ConsoleActions.Then(
                DashboardResponses.ThenReset(Fragment(scope), KeysView.OAuthFormId),
                DashboardTones.Ok,
                $"Public client {created.Client.ClientId} is ready. Use PKCE with /oauth/authorize.",
                "OAuth application created");
        }

        return Reveal(
            scope,
            KeysView.OAuthReveal($"OAuth application '{created.Client.Name}' created", created.Client, secret),
            $"Confidential client {created.Client.ClientId} is ready.",
            "OAuth application created",
            KeysView.OAuthFormId);
    }
}

public sealed class UpdateOAuthClientActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : KeysActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "oauth/update";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var clientId = form["clientId"];
        var name = form["name"];
        var redirectUris = KeysView.ParseRedirectUris(form.Raw("redirectUris"));
        if (clientId.Length == 0)
        {
            return Invalid("Choose the OAuth application to edit.", "Client required");
        }

        if (name.Length is 0 or > KeysView.MaxNameLength)
        {
            return Invalid($"Give the application a name of 1 to {KeysView.MaxNameLength} characters.", "Name required");
        }

        if (redirectUris.Count == 0)
        {
            return Invalid("Add at least one redirect URI.", "Redirect URI required");
        }

        var request = new UpdateOAuthClientRequest(name, redirectUris);
        return await scope.Client.OAuthClients.UpdateAsync(projectId, clientId, request, cancellationToken) switch
        {
            OAuthClientInfo updated => Done(scope, $"'{updated.Name}' now allows {updated.RedirectUris.Count} redirect URIs.", "Application updated"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class RotateOAuthSecretActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : KeysActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "oauth/rotate-secret";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var clientId = form["clientId"];
        if (clientId.Length == 0)
        {
            return Invalid("Choose the OAuth application whose secret should rotate.", "Client required");
        }

        return await scope.Client.OAuthClients.RotateSecretAsync(projectId, clientId, cancellationToken) switch
        {
            CreatedOAuthClientResponse { ClientSecret: { Length: > 0 } secret } rotated => Reveal(
                scope,
                KeysView.OAuthReveal($"Client secret for '{rotated.Client.Name}' rotated", rotated.Client, secret),
                $"The previous secret for {rotated.Client.ClientId} no longer works.",
                "Secret rotated"),
            CreatedOAuthClientResponse rotated => Invalid($"{rotated.Client.ClientId} is a public client and has no secret to rotate.", "No secret"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class DeleteOAuthClientActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : KeysActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "oauth/delete";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var clientId = form["clientId"];
        if (clientId.Length == 0)
        {
            return Invalid("Choose the OAuth application to delete.", "Client required");
        }

        return await scope.Client.OAuthClients.DeleteOAuthClientAsync(projectId, clientId, cancellationToken) switch
        {
            DeletedResponse => Done(scope, $"OAuth application {clientId} was deleted.", "Application deleted"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}
