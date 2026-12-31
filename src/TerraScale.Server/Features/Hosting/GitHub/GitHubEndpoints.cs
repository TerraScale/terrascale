using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.GitHub;

public sealed record AddTrust(string Repository, string App, string ProductionBranch = "main", string? Environment = null, bool AllowPreviews = false, string PreviewData = "empty", string PreviewSecrets = "preview");
public sealed record GitHubExchange(string Token, string? App = null);

internal static class TrustAccess
{
    internal const string Path = "/projects/{projectId}/github/trusts";
    internal static async ValueTask<OwnerSessionOutcome> CheckAsync(HttpContext context, RequestAuth auth, CancellationToken ct)
    {
        var project = context.Request.RouteValues["projectId"]?.ToString() ?? "";
        return await auth.AuthorizeUserRoleAsync(context, project, ProjectRole.Admin, ct) switch
        {
            ProjectRoleGranted { Project.IsPlatform: true } => new AccessDenied(403, new ApiError("platform_owner_only", "Platform access cannot be delegated.")),
            ProjectRoleGranted granted => new OwnerSessionGranted(granted.User, granted.Project),
            AccessDenied denied => denied,
        };
    }
}

public sealed class ListGitHubTrustsEndpoint(RequestAuth auth, GitHubTrustStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(TrustAccess.Path);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List trusted GitHub repositories");
        Description("Lists the repositories that deploy apps of this project from GitHub Actions without a stored key. Requires a signed-in project admin.");
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        await TrustAccess.CheckAsync(HttpContext, auth, cancellationToken) switch
        {
            OwnerSessionGranted grant => Results.Json(new { items = await store.FindAsync("project_id", grant.Project.Id, cancellationToken) }, ServerJson.Options),
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
        };
}

public sealed class AddGitHubTrustEndpoint(RequestAuth auth, GitHubTrustStore store, AuditStore audit, CredentialAuthors authors, FleetKeyAccess fleet) : Endpoint<AddTrust, IResult>
{
    public override void Configure()
    {
        Post(TrustAccess.Path);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Trust a GitHub repository");
        Description("Lets GitHub Actions of one repository deploy one app from its production branch and, if allowed, manage previews of pull requests. Requires a signed-in project admin.");
    }

    public override async ValueTask<IResult> HandleAsync(AddTrust request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var access = await TrustAccess.CheckAsync(HttpContext, auth, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted grant => await AddAsync(grant.Project.Id, grant.User.UserId, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> AddAsync(string project, string user, AddTrust request, CancellationToken ct)
    {
        if (request.Repository?.Split('/') is not [var owner, var repo] || owner.Length is 0 or > 39 || repo.Length is 0 or > 100
            || !owner.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-')
            || !repo.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_') || repo is "." or ".."
            || request.PreviewData is not ("empty" or "copy" or "live")
            || request.PreviewSecrets is not ("preview" or "production")
            || !AppOrigins.IsValidName(request.App) || AppOrigins.IsReservedName(request.App) || string.IsNullOrWhiteSpace(request.ProductionBranch)
            || request.ProductionBranch.Length > 255 || request.ProductionBranch.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c))
            || request.Environment is { } env && (string.IsNullOrWhiteSpace(env) || env.Length > 255 || env.Any(char.IsControl)))
        {
            return RequestAuth.ErrorResult(400, "invalid_trust", "Enter owner/repository, an app and a production branch.");
        }
        if (request.AllowPreviews && await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked) { return blocked; }
        switch (await authors.OfUserAsync(project, user, user, ct))
        {
            case CredentialAuthorDenied denied: return RequestAuth.ErrorResult(403, "member_removed", denied.Message);
            case SystemStorageError error: return RequestAuth.StorageErrorResult(error.Message);
            case CredentialAuthor or NoCredentialAuthor: break;
        }
        if (await store.AddAsync(project, user, request, ct) is not { } trust)
        {
            return RequestAuth.ErrorResult(409, "trust_conflict", "Check the repository and app, then try again.");
        }
        return await audit.RecordedAsync(HttpContext, Results.Json(trust, ServerJson.Options, statusCode: 201), project,
            "github.trust_added", "github_trust", trust.Id, AuditStore.Details(("repository", trust.Repository), ("app", trust.App)));
    }
}

public sealed class RemoveGitHubTrustEndpoint(RequestAuth auth, GitHubTrustStore store, AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(TrustAccess.Path + "/{id}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Remove a trusted GitHub repository");
        Description("Removes the trust and ends its access tokens at once. Requires a signed-in project admin.");
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        await TrustAccess.CheckAsync(HttpContext, auth, cancellationToken) switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted grant => await RemoveAsync(grant.Project.Id, cancellationToken),
        };

    private async ValueTask<IResult> RemoveAsync(string project, CancellationToken ct)
    {
        var id = HttpContext.Request.RouteValues["id"]?.ToString() ?? "";
        if (await store.GetAsync(id, ct) is not { } trust || trust.ProjectId != project || !await store.DeleteAsync(id, ct))
        {
            return RequestAuth.ErrorResult(404, "trust_missing", "Refresh the list and try again.");
        }
        return await audit.RecordedAsync(HttpContext, Results.NoContent(), project, "github.trust_removed", "github_trust", id,
            AuditStore.Details(("repository", trust.Repository), ("app", trust.App)));
    }
}

internal sealed class GitHubTokenEndpoint(GitHubVerifier verifier, GitHubTrustStore store, AuditStore audit, LocalRateLimiter limiter) : Endpoint<GitHubExchange, IResult>
{
    public override void Configure()
    {
        Post("/auth/github/token");
        AllowAnonymous();
        Tags("Auth");
        Summary("Exchange a GitHub Actions identity for app access");
        Description("Verifies a GitHub Actions OpenID Connect token and returns a 15-minute token that can deploy one app or manage one preview.");
    }

    public override async ValueTask<IResult> HandleAsync(GitHubExchange request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        AuthHttp.NoStore(HttpContext);
        var address = LocalRateLimiter.ClientKey(HttpContext.Connection.RemoteIpAddress);
        if (limiter.Acquire("github:" + address, 30) is RateLimitExceeded blocked)
        {
            return AuthHttp.Throttled(HttpContext, blocked.RetryAfter);
        }
        var verified = await verifier.VerifyAsync(request.Token, cancellationToken);
        var repository = verified switch
        {
            GitHubClaims claims => claims.Repository,
            Refused refusal => refusal.Repository,
        };
        if (repository is not { Length: > 0 and <= 141 }) { return Denied(); }
        await store.Gate.WaitAsync(cancellationToken);
        try
        {
            var trusts = await store.FindAsync("repository", repository.ToLowerInvariant(), cancellationToken);
            var matches = trusts.Where(t => request.App is null || request.App == t.App).Take(2).ToArray();
            if (matches is not [var trust])
            {
                foreach (var candidate in trusts.Take(8)) { await RefuseAsync(candidate, matches.Length == 0 ? "app" : "ambiguous"); }
                return Denied();
            }
            return verified switch
            {
                Refused error => await RefuseAsync(trust, error.Reason),
                GitHubClaims claims => await store.IssueAsync(trust, claims, cancellationToken) switch
                {
                    Refused error => await RefuseAsync(trust, error.Reason),
                    Issued issued => await SuccessAsync(trust, issued),
                },
            };
        }
        finally { store.Gate.Release(); }
    }

    private async ValueTask<IResult> SuccessAsync(GitHubTrust trust, Issued issued)
    {
        if (trust.LastUsedAt is null)
        {
            await audit.RecordAsync(HttpContext, trust.ProjectId, "github.trust_first_used", "github_trust", trust.Id);
        }
        return Results.Json(issued, ServerJson.Options);
    }

    private async ValueTask<IResult> RefuseAsync(GitHubTrust trust, string reason)
    {
        await audit.RecordAsync(HttpContext, trust.ProjectId, "github.refused", "github_trust", trust.Id, AuditStore.Details(("reason", reason)));
        return Denied();
    }

    private static IResult Denied() => RequestAuth.ErrorResult(401, "github_denied", "GitHub sign-in failed. Check the workflow and app settings.");
}
