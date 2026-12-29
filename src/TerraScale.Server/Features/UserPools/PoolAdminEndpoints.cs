namespace TerraScale.Server.Features.UserPools;

public sealed class GetUserPoolEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, UserPoolInfo>
{
    public override void Configure()
    {
        Get(Root);
        About("Get a user pool", "Returns the settings of the pool and the client IDs of its sign-in providers, never a secret. Needs any auth:pools, auth:users or auth:sign-in scope.");
    }

    protected override ValueTask<PoolResult<UserPoolInfo>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.DescribeAsync(pool, cancellationToken);
}

public sealed class GetUserPoolJwksEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolJwks>
{
    public override void Configure()
    {
        Get(Root + "/jwks");
        About("Get the public signing keys", "Returns the ES256 keys that verify access tokens of the pool, as a JWKS document. Needs the scope auth:sign-in, auth:users:read or auth:users:write.");
    }

    protected override ValueTask<PoolResult<PoolJwks>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.JwksAsync(pool, cancellationToken);
}

public sealed class ListPoolUsersEndpoint(UserPools pools, PoolTenantReach reach) : PoolEndpoint<PoolPageQuery, PoolUserList>
{
    public override void Configure()
    {
        Get(Root + "/users");
        About("List or find users", "Lists users by ID. Send email or username to find one user, or tenantId to list the users that are linked to a tenant. limit is 1 to 100." + ReadUsers);
    }

    protected override async ValueTask<PoolResult<PoolUserList>> RunAsync(PoolContext pool, PoolPageQuery request, CancellationToken cancellationToken) =>
        request.TenantId is { } tenantId && await reach.RefusalAsync(HttpContext, pool.ProjectId, tenantId, mustExist: false, cancellationToken) is { } refusal
            ? refusal
            : await pools.ListUsersAsync(pool, request.Limit, request.Cursor, request.Email, request.Username, request.TenantId, cancellationToken);
}

public sealed class CreatePoolUserEndpoint(UserPools pools) : PoolEndpoint<CreatePoolUserRequest, PoolUser>
{
    public override void Configure()
    {
        Post(Root + "/users");
        About("Create a user", "Creates a user with an email, a username or both. You may choose the ID. Without a password the user signs in with a passkey, a provider or after a password reset." + WriteUsers, new UserPoolRoute(Grows: true));
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, CreatePoolUserRequest request, CancellationToken cancellationToken) =>
        pools.CreateUserAsync(pool, request, cancellationToken);
}

public sealed class GetPoolUserEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolUser>
{
    public override void Configure()
    {
        Get(UserRoute);
        About("Get a user", "Returns one user." + ReadUsers);
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.GetUserAsync(pool, Value("userId"), cancellationToken);
}

public sealed class UpdatePoolUserEndpoint(UserPools pools) : PoolEndpoint<UpdatePoolUserRequest, PoolUser>
{
    public override void Configure()
    {
        Patch(UserRoute);
        About("Change a user", "Changes the fields you send. Send email with emailVerified true to mark that address as verified. An empty email, username or name removes it. metadata is replaced as a whole. A new email of a user who can already sign in stays in pendingEmail until it is verified, unless you also send emailVerified true. A new password ends every session." + WriteUsers);
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, UpdatePoolUserRequest request, CancellationToken cancellationToken) =>
        pools.UpdateUserAsync(pool, Value("userId"), request, cancellationToken);
}

public sealed class DeletePoolUserEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolUserDeleted>
{
    public override void Configure()
    {
        Delete(UserRoute);
        About("Delete a user", "Deletes the user, ends every session and removes passkeys, provider links and tenant links." + WriteUsers);
    }

    protected override ValueTask<PoolResult<PoolUserDeleted>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.DeleteUserAsync(pool, Value("userId"), cancellationToken);
}

public sealed class DisablePoolUserEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolUser>
{
    public override void Configure()
    {
        Post(UserRoute + "/disable");
        About("Disable a user", "Blocks sign-in and ends every session at once." + WriteUsers);
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.SetDisabledAsync(pool, Value("userId"), true, cancellationToken);
}

public sealed class EnablePoolUserEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolUser>
{
    public override void Configure()
    {
        Post(UserRoute + "/enable");
        About("Enable a user", "Lets a disabled user sign in again. Earlier sessions stay ended." + WriteUsers);
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.SetDisabledAsync(pool, Value("userId"), false, cancellationToken);
}

public sealed class ListPoolUserSessionsEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolSessionList>
{
    public override void Configure()
    {
        Get(UserRoute + "/sessions");
        About("List the sessions of a user", "Lists the live sessions with the last use and the client you reported." + ReadUsers);
    }

    protected override ValueTask<PoolResult<PoolSessionList>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.ListSessionsAsync(pool, Value("userId"), cancellationToken);
}

public sealed class RevokePoolUserSessionsEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolRevoked>
{
    public override void Configure()
    {
        Delete(UserRoute + "/sessions");
        About("End all sessions of a user", "Ends every session of the user on every server at once." + WriteUsers);
    }

    protected override ValueTask<PoolResult<PoolRevoked>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.RevokeUserSessionsAsync(pool, Value("userId"), cancellationToken);
}

public sealed class RevokePoolSessionEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolRevoked>
{
    public override void Configure()
    {
        Delete(Root + "/sessions/{sessionId}");
        About("End a session", "Ends one session on every server at once. The answer has sessions 0 when it had already ended." + WriteUsers);
    }

    protected override ValueTask<PoolResult<PoolRevoked>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.RevokeSessionAsync(pool, Value("sessionId"), cancellationToken);
}

public sealed class RemovePoolUserTotpEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolUser>
{
    public override void Configure()
    {
        Delete(UserRoute + "/totp");
        About("Remove the authenticator app of a user", "Turns off the second factor for a user who lost it. Check who asks first." + WriteUsers);
    }

    protected override ValueTask<PoolResult<PoolUser>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.RemoveUserTotpAsync(pool, Value("userId"), cancellationToken);
}

public sealed class ListPoolUserPasskeysEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolPasskeyList>
{
    public override void Configure()
    {
        Get(UserRoute + "/passkeys");
        About("List the passkeys of a user", "Lists names and dates, never key material." + ReadUsers);
    }

    protected override ValueTask<PoolResult<PoolPasskeyList>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        pools.ListPasskeysAsync(pool, Value("userId"), cancellationToken);
}

public sealed class ListPoolUserTenantsEndpoint(UserPools pools, PoolTenantReach reach) : PoolEndpoint<PoolNoInput, PoolTenantLinkList>
{
    public override void Configure()
    {
        Get(UserRoute + "/tenants");
        About("List the tenants of a user", "Lists the tenant links of the user with their roles." + ReadUsers);
    }

    protected override async ValueTask<PoolResult<PoolTenantLinkList>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken)
    {
        var listed = await pools.ListTenantLinksAsync(pool, Value("userId"), cancellationToken);
        return listed is PoolTenantLinkList links ? await reach.VisibleAsync(HttpContext, pool.ProjectId, links, cancellationToken) : listed;
    }
}

public sealed class ListPoolEventsEndpoint(UserPools pools, PoolTenantReach reach) : PoolEndpoint<PoolPageQuery, PoolEventList>
{
    public override void Configure()
    {
        Get(Root + "/events");
        About("List audit events", "Lists sign-ins, failures and changes of the pool, newest first. Send userId for one user. Events are kept for 90 days and hold no secret." + ReadUsers);
    }

    protected override async ValueTask<PoolResult<PoolEventList>> RunAsync(PoolContext pool, PoolPageQuery request, CancellationToken cancellationToken)
    {
        var listed = await pools.EventsAsync(pool, request.UserId, request.Limit, request.Cursor, cancellationToken);
        return listed is PoolEventList events ? await reach.WithoutTenantsAsync(HttpContext, events, cancellationToken) : listed;
    }
}

public sealed class ExportPoolUsersEndpoint(UserPools pools) : PoolEndpoint<PoolPageQuery, PoolExportResponse>
{
    public override void Configure()
    {
        Get(Root + "/export");
        About("Export users", "Returns up to 100 users for each page in the format of the import, without passwords, authenticator secrets and passkeys." + ReadUsers);
    }

    protected override ValueTask<PoolResult<PoolExportResponse>> RunAsync(PoolContext pool, PoolPageQuery request, CancellationToken cancellationToken) =>
        pools.ExportAsync(pool, request.Limit, request.Cursor, false, cancellationToken);
}

public sealed class ExportPoolUsersWithSecretsEndpoint(UserPools pools) : PoolEndpoint<PoolPageQuery, PoolExportResponse>
{
    public override void Configure()
    {
        Get(Root + "/export/secrets");
        About("Export users with secrets", "Like the export, with password hashes, authenticator secrets and passkeys, so that the users can move to another pool. Recovery codes are not included. Needs the scopes auth:pools:manage and auth:users:read.");
    }

    protected override ValueTask<PoolResult<PoolExportResponse>> RunAsync(PoolContext pool, PoolPageQuery request, CancellationToken cancellationToken) =>
        pools.ExportAsync(pool, request.Limit, request.Cursor, true, cancellationToken);
}

public sealed class ImportPoolUsersEndpoint(UserPools pools) : PoolEndpoint<PoolImportRequest, PoolImportResponse>
{
    public override void Configure()
    {
        Post(Root + "/import");
        About("Import users", "Imports up to 500 users with their existing password hashes. ASP.NET Core Identity v2 and v3 hashes are upgraded to Argon2id at the first correct sign-in. The call can be repeated: a user that exists stays as it is, or is updated with updateExisting, and a password that changed after the import is never replaced. A row whose email belongs to an account that someone made and never verified fails, or deletes that account with replaceUnverified. Each row has its own result." + WriteUsers, new UserPoolRoute(Grows: true));
    }

    protected override ValueTask<PoolResult<PoolImportResponse>> RunAsync(PoolContext pool, PoolImportRequest request, CancellationToken cancellationToken) =>
        pools.ImportAsync(pool, request, cancellationToken);
}

public sealed class ReadPoolRevocationsEndpoint(UserPools pools) : PoolEndpoint<PoolRevocationQuery, PoolRevocationList>
{
    public override void Configure()
    {
        Get(Root + "/revocations");
        About("Read the revocation stream", "Without after, returns the sessions that ended within the last hour and a cursor. With after, returns what ended since, and waits up to waitSeconds (0 to 25) for the next one. reset true means that the cursor is not known: start again without after. Needs the scope auth:sign-in, auth:users:read or auth:users:write.");
    }

    protected override ValueTask<PoolResult<PoolRevocationList>> RunAsync(PoolContext pool, PoolRevocationQuery request, CancellationToken cancellationToken) =>
        pools.RevocationsAsync(pool, request.After, request.WaitSeconds, cancellationToken);
}

public sealed class DeletePoolUserPasskeyEndpoint(UserPools pools) : PoolEndpoint<PoolNoInput, PoolUserDeleted>
{
    public override void Configure()
    {
        Delete(UserRoute + "/passkeys/{passkeyId}");
        About("Delete a passkey", "Removes a passkey of the user." + WriteUsers);
    }

    protected override async ValueTask<PoolResult<PoolUserDeleted>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        await pools.DeletePasskeyAsync(pool, Value("userId"), Value("passkeyId"), cancellationToken) switch
        {
            PoolDone => new PoolUserDeleted(Value("passkeyId"), true),
            PoolError error => error,
        };
}

public sealed class UnlinkPoolUserTenantEndpoint(UserPools pools, PoolTenantReach reach) : PoolEndpoint<PoolNoInput, PoolUserDeleted>
{
    public override void Configure()
    {
        Delete(UserRoute + "/tenants/{tenantId}");
        About("Remove a tenant link", "Removes the link between the user and the tenant." + WriteUsers);
    }

    protected override async ValueTask<PoolResult<PoolUserDeleted>> RunAsync(PoolContext pool, PoolNoInput request, CancellationToken cancellationToken) =>
        await reach.RefusalAsync(HttpContext, pool.ProjectId, Value("tenantId"), mustExist: false, cancellationToken) is { } refusal
            ? refusal
            : await pools.UnlinkTenantAsync(pool, Value("userId"), Value("tenantId"), cancellationToken) switch
            {
                PoolDone => new PoolUserDeleted(Value("tenantId"), true),
                PoolError error => error,
            };
}
