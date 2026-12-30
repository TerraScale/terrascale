namespace TerraScale.Server.Features.UserPools;

public sealed class ListOwnPoolSessionsEndpoint(UserPools pools) : PoolEndpoint<PoolAccessRequest, PoolSessionList>
{
    public override void Configure()
    {
        Post(Root + "/account/sessions");
        About("List your own sessions", "Lists the live sessions of the user, with the last use and the client you reported. It reaches only the user of accessToken." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolSessionList>> RunAsync(PoolContext pool, PoolAccessRequest request, CancellationToken cancellationToken) =>
        pools.ListOwnSessionsAsync(pool, request.AccessToken, cancellationToken);
}

public sealed class EndOwnPoolSessionEndpoint(UserPools pools) : PoolEndpoint<PoolEndSessionRequest, PoolRevoked>
{
    public override void Configure()
    {
        Post(Root + "/account/sessions/end");
        About("End one of your own sessions", "Ends one session of the user on every server at once. The answer has sessions 0 when the user has no such session. It reaches only the user of accessToken." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolRevoked>> RunAsync(PoolContext pool, PoolEndSessionRequest request, CancellationToken cancellationToken) =>
        pools.EndOwnSessionAsync(pool, request, cancellationToken);
}

public sealed class SignOutEverywhereEndpoint(UserPools pools) : PoolEndpoint<PoolSignOutEverywhereRequest, PoolRevoked>
{
    public override void Configure()
    {
        Post(Root + "/account/sign-out-everywhere");
        About("Sign out everywhere", "Ends every session of the user on every server at once. With keepCurrent, the session of accessToken stays. It reaches only the user of accessToken." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolRevoked>> RunAsync(PoolContext pool, PoolSignOutEverywhereRequest request, CancellationToken cancellationToken) =>
        pools.SignOutEverywhereAsync(pool, request, cancellationToken);
}

public sealed class UpdateOwnPoolAccountEndpoint(UserPools pools) : PoolEndpoint<PoolUpdateAccountRequest, PoolUser>
{
    public override void Configure()
    {
        Post(Root + "/account/update");
        About("Change your own name", "Changes the name of the user. An empty name removes it. Access tokens show the new name after the next refresh. It reaches only the user of accessToken." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, PoolUpdateAccountRequest request, CancellationToken cancellationToken) =>
        pools.UpdateOwnAccountAsync(pool, request, cancellationToken);
}

public sealed class ListOwnPoolPasskeysEndpoint(UserPools pools) : PoolEndpoint<PoolAccessRequest, PoolPasskeyList>
{
    public override void Configure()
    {
        Post(Root + "/account/passkeys");
        About("List your own passkeys", "Lists the names, domains and dates of the passkeys of the user, never key material. It reaches only the user of accessToken." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolPasskeyList>> RunAsync(PoolContext pool, PoolAccessRequest request, CancellationToken cancellationToken) =>
        pools.ListOwnPasskeysAsync(pool, request.AccessToken, cancellationToken);
}

public sealed class DeleteOwnPoolPasskeyEndpoint(UserPools pools) : PoolEndpoint<PoolDeletePasskeyRequest, PoolUserDeleted>
{
    public override void Configure()
    {
        Post(Root + "/account/passkeys/delete");
        About("Delete one of your own passkeys", "Removes a passkey of the user. Needs a sign-in within the last 15 minutes. 409 last_sign_in_method protects a user who has no other way to sign in. It reaches only the user of accessToken." + SignInScope);
    }

    protected override async ValueTask<PoolResult<PoolUserDeleted>> RunAsync(PoolContext pool, PoolDeletePasskeyRequest request, CancellationToken cancellationToken) =>
        await pools.DeleteOwnPasskeyAsync(pool, request, cancellationToken) switch
        {
            PoolDone => new PoolUserDeleted(request.PasskeyId, true),
            PoolError error => error,
        };
}

public sealed class ExportOwnPoolAccountEndpoint(UserPools pools, PoolTenantReach reach) : PoolEndpoint<PoolAccountExportRequest, PoolAccountExport>
{
    public override void Configure()
    {
        Post(Root + "/account/export");
        About("Export your own data", "Returns everything the pool holds about the user for a privacy request: profile, sessions, passkeys, provider links, tenant links and audit events, never a secret. Events come 100 at a time: send nextEventsCursor as eventsCursor for the next ones. Needs a sign-in within the last 15 minutes. It reaches only the user of accessToken." + SignInScope);
    }

    protected override async ValueTask<PoolResult<PoolAccountExport>> RunAsync(PoolContext pool, PoolAccountExportRequest request, CancellationToken cancellationToken)
    {
        var exported = await pools.ExportOwnAccountAsync(pool, request, cancellationToken);
        if (exported is not PoolAccountExport data)
        {
            return exported;
        }

        var events = await reach.WithoutTenantsAsync(HttpContext, new PoolEventList(data.Events, data.NextEventsCursor), cancellationToken);
        return await reach.VisibleAsync(HttpContext, pool.ProjectId, new PoolTenantLinkList(data.Tenants), cancellationToken) switch
        {
            PoolTenantLinkList visible => data with { Tenants = visible.Items, Events = events.Items },
            PoolError error => error,
        };
    }
}

public sealed class StartEmailSignInEndpoint(UserPools pools, PoolQuota quotas) : PoolEndpoint<PoolEmailSignInRequest, PoolEmailSignInStart>
{
    public override void Configure()
    {
        Post(Root + "/email/sign-in/start");
        About("Start a sign-in by email", "Returns a challengeToken for this browser and, when an email may be sent, delivery with the address, an 8-digit code and a token for a link. Your server sends the email; TerraScale sends nothing. Both last 10 minutes, and using one ends the other. The status and the work are the same for an unknown address: show the visitor the same text always. With signUp, an unknown address gets an email too, and its user is created at the finish. Needs emailSignInEnabled." + SignInScope);
    }

    protected override async ValueTask<PoolResult<PoolEmailSignInStart>> RunAsync(PoolContext pool, PoolEmailSignInRequest request, CancellationToken cancellationToken) =>
        request.SignUp && await quotas.RefusalAsync(pool.OwnerId, pool.ProjectId, cancellationToken) is { } full
            ? full
            : await pools.StartEmailSignInAsync(pool, request, cancellationToken);
}

public sealed class FinishEmailSignInEndpoint(UserPools pools) : PoolEndpoint<PoolEmailSignInFinishRequest, PoolSignInResponse>
{
    public override void Configure()
    {
        Post(Root + "/email/sign-in/finish");
        About("Finish a sign-in by email", "Send token from the link, or challengeToken with the code. A challenge accepts 5 attempts. The email counts as verified afterwards. When it was not verified before, a stranger may have made the account, so its password, passkeys, authenticator app, provider links and sessions are removed. A user with an authenticator app still gets mfa_required." + SignInScope);
    }

    protected override ValueTask<PoolResult<PoolSignInResponse>> RunAsync(PoolContext pool, PoolEmailSignInFinishRequest request, CancellationToken cancellationToken) =>
        pools.FinishEmailSignInAsync(pool, request, cancellationToken);
}

public sealed class ListPasskeyDomainsEndpoint(UserPools pools) : PoolEndpoint<PoolPageQuery, PoolPasskeyDomainList>
{
    public override void Configure()
    {
        Get(Root + "/passkey-domains");
        About("List the passkey domains", "Lists the domains that accept passkeys besides the one in the settings of the pool. limit is 1 to 100. Needs the scope auth:pools:manage.");
    }

    protected override ValueTask<PoolResult<PoolPasskeyDomainList>> RunAsync(PoolContext pool, PoolPageQuery request, CancellationToken cancellationToken) =>
        pools.ListPasskeyDomainsAsync(pool, request.Limit, request.Cursor, cancellationToken);
}

public sealed class SavePasskeyDomainEndpoint(UserPools pools) : PoolEndpoint<PoolPasskeyDomainRequest, PoolPasskeySettings>
{
    public override void Configure()
    {
        Put(Root + "/passkey-domains/{rpId}");
        About("Add or change a passkey domain", "Lets users of this pool add and use passkeys on another domain, such as the own domain of a tenant. Add only domains that you control or serve: a page there can sign users in. Send rpId at the start of a passkey step to use it. Needs the scope auth:pools:manage.");
    }

    protected override ValueTask<PoolResult<PoolPasskeySettings>> RunAsync(PoolContext pool, PoolPasskeyDomainRequest request, CancellationToken cancellationToken) =>
        pools.SavePasskeyDomainAsync(pool, Value("rpId"), request, cancellationToken);
}

public sealed class DeletePasskeyDomainEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolUserDeleted>
{
    public override void Configure()
    {
        Delete(Root + "/passkey-domains/{rpId}");
        About("Remove a passkey domain", "Passkeys of this domain stop working at once. They work again when you add the domain again. Needs the scope auth:pools:manage.");
    }

    protected override async ValueTask<PoolResult<PoolUserDeleted>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        await pools.DeletePasskeyDomainAsync(pool, Value("rpId"), cancellationToken) switch
        {
            PoolDone => new PoolUserDeleted(Value("rpId"), true),
            PoolError error => error,
        };
}
