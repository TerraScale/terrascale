using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.GitHub;

public sealed record GitHubTrust(string Id, string ProjectId, string Repository, string? RepositoryId, string? OwnerId,
    string App, string ProductionBranch, string? Environment, bool AllowPreviews, string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, string PreviewData = "empty", string PreviewSecrets = "preview");

internal sealed record GitHubPreview(string Key, string Data, string Secrets);

internal sealed record Grant(string Trust, string RepositoryId, string OwnerId, string? PreviewKey, DateTimeOffset Expires);
internal sealed record Issued(string AccessToken, int ExpiresIn, string ProjectId, string App, string Access, string ProductionBranch, string PreviewData, string? PreviewKey, string PreviewSecrets);
internal readonly union ExchangeResult(Issued, Refused);

public sealed class GitHubTrustStore(DocumentEngine engine, AuthLedger ledger, TimeProvider clock) : IServerInitializer, IDisposable
{
    private const string Collection = "github_trusts";
    private static readonly object PreviewItem = new();

    internal static GitHubPreview? PreviewFor(HttpContext context) => context.Items[PreviewItem] as GitHubPreview;

    internal readonly SemaphoreSlim Gate = new(1);
    public void Dispose() => Gate.Dispose();

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        var definition = new CreateCollectionRequest(Collection, CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("repository", FieldType.Text, Required: true),
                new FieldDefinition("app", FieldType.Text, Required: true),
                new FieldDefinition("trust", FieldType.Text, Required: true),
            ],
            [
                new IndexDefinition("github_project", ["project_id"]),
                new IndexDefinition("github_repository_app", ["repository", "app", "project_id"], Unique: true),
            ]);
        return await engine.CreateCollectionAsync(SystemStore.SystemDb, definition, cancellationToken) switch
        {
            CollectionDefinition or CollectionAlreadyExists => new StartupReady(),
            EngineValidationFailure v => new StartupFailed(Collection, v.Message),
            StorageFailure s => new StartupFailed(Collection, s.Detail),
        };
    }

    private static GitHubTrust Read(StoredDocument row) =>
        JsonSerializer.Deserialize<GitHubTrust>(SystemDocuments.ReadRequiredString(row, "trust"), ServerJson.Options)!;

    internal async ValueTask<GitHubTrust[]> FindAsync(string field, string value, CancellationToken ct)
    {
        var filter = new FilterNode(FilterOperator.Eq, field, SystemDocuments.ToElement(value));
        var outcome = await engine.QueryAsync(SystemStore.SystemDb, Collection, new QueryRequest(Where: filter, Limit: 1000, IncludeTotal: false), ct);
        return outcome is QueryResponse rows ? [.. rows.Items.Select(Read)] : [];
    }

    internal async ValueTask<GitHubTrust?> GetAsync(string id, CancellationToken ct) =>
        await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, id, cancellationToken: ct) is StoredDocument row ? Read(row) : null;

    internal async ValueTask<bool> DeleteAsync(string id, CancellationToken ct) =>
        await engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, id, ct) is DocumentDeleted;

    internal async ValueTask<int> DeleteAppAsync(AppKey key, CancellationToken ct)
    {
        var deleted = 0;
        foreach (var trust in await FindAsync("project_id", key.ProjectId, ct))
        {
            if (trust.App == key.Name && await DeleteAsync(trust.Id, ct))
            {
                deleted++;
            }
        }

        return deleted;
    }

    internal async ValueTask<GitHubTrust?> AddAsync(string project, string user, AddTrust request, CancellationToken ct)
    {
        var trust = new GitHubTrust(Guid.NewGuid().ToString("N"), project, request.Repository, null, null, request.App,
            request.ProductionBranch, request.Environment, request.AllowPreviews, user, clock.GetUtcNow(), null, request.PreviewData, request.PreviewSecrets);
        var data = SystemDocuments.BuildJson(new()
        {
            ["project_id"] = project, ["repository"] = request.Repository.ToLowerInvariant(), ["app"] = request.App,
            ["trust"] = JsonSerializer.Serialize(trust, ServerJson.Options),
        });
        return await engine.InsertDocumentAsync(SystemStore.SystemDb, Collection, data, trust.Id, ct) is StoredDocument ? trust : null;
    }

    internal async ValueTask<ExchangeResult> IssueAsync(GitHubTrust trust, GitHubClaims claims, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (trust.LastUsedAt is null && trust.CreatedAt.AddDays(7) <= now) { return new Refused("unused_trust_expired"); }
        if (trust.RepositoryId is not null && (claims.RepositoryId != trust.RepositoryId || claims.OwnerId != trust.OwnerId))
        {
            return new Refused("repository_identity_changed");
        }
        var production = claims.Ref == "refs/heads/" + trust.ProductionBranch;
        var preview = claims.Event == "pull_request" || (claims.Event == "push" && !production && claims.Ref.StartsWith("refs/heads/", StringComparison.Ordinal) && claims.Ref.Length > 11);
        if (preview && !trust.AllowPreviews) { return new Refused("previews_disabled"); }
        string? previewKey = null;
        if (claims.Event == "pull_request")
        {
            if (claims.Ref.Split('/') is not ["refs", "pull", { Length: > 0 and <= 20 } number, "merge"]
                || number[0] == '0' || !number.All(char.IsAsciiDigit)) { return new Refused("pull_request_ref"); }
            previewKey = "pr-" + number;
        }
        else if (preview)
        {
            previewKey = "branch-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(claims.Ref)))[..12];
        }
        if (!preview)
        {
            if (claims.Event is not ("push" or "workflow_dispatch")) { return new Refused("event"); }
            if (!production) { return new Refused("branch"); }
            if (trust.Environment is not null && trust.Environment != claims.Environment) { return new Refused("environment"); }
        }
        if (claims.Exp <= now.ToUnixTimeSeconds()) { return new Refused("expiry"); }
        var subject = ledger.TokenKey("github-jti", claims.Jti);
        var token = "ts_gh_" + subject + "." + CryptoService.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var grant = new Grant(trust.Id, claims.RepositoryId, claims.OwnerId, previewKey, now.AddMinutes(15));
        var redemption = new Redemption(RedemptionKind.GitHubActions, subject, trust.CreatedBy, ledger.TokenKey("github-grant", token),
            JsonSerializer.Serialize(grant, ServerJson.Options), DateTimeOffset.FromUnixTimeSeconds(Math.Max(claims.Exp, grant.Expires.ToUnixTimeSeconds() + 1)));
        switch (await ledger.RecordAndCheckAsync([redemption], ct))
        {
            case ReuseDetected: return new Refused("replay");
            case SystemStorageError: return new Refused("ledger_unavailable");
            case SingleRedemption: break;
        }
        var used = trust with { RepositoryId = claims.RepositoryId, OwnerId = claims.OwnerId, LastUsedAt = now };
        var patch = SystemDocuments.BuildJson(new() { ["trust"] = JsonSerializer.Serialize(used, ServerJson.Options) });
        if (await engine.UpdateDocumentAsync(SystemStore.SystemDb, Collection, trust.Id, patch, true, ct) is not StoredDocument)
        {
            return new Refused("trust_update_failed");
        }
        return new Issued(token, 900, trust.ProjectId, trust.App, preview ? "preview" : "deploy", trust.ProductionBranch, trust.PreviewData, previewKey, trust.PreviewSecrets);
    }

    internal async ValueTask<CallerIdentity> AuthenticateAsync(HttpContext context, string token, CancellationToken ct)
    {
        var denied = new UnauthorizedCaller("Invalid GitHub credential.");
        if (token.Length != 114 || token[70] != '.' || await ledger.GitHubGrantAsync(token[6..70], token, ct) is not { } json
            || JsonSerializer.Deserialize<Grant>(json, ServerJson.Options) is not { } grant || grant.Expires <= clock.GetUtcNow()
            || await GetAsync(grant.Trust, ct) is not { } trust || trust.RepositoryId != grant.RepositoryId || trust.OwnerId != grant.OwnerId
            || context.Request.RouteValues["app"]?.ToString() != trust.App || context.Request.RouteValues["projectId"]?.ToString() != trust.ProjectId)
        {
            return denied;
        }
        var rule = ProjectAccessPolicy.For(context);
        var preview = grant.PreviewKey is not null;
        var scope = preview ? ApiKeyScopes.AppsPreview : ApiKeyScopes.AppsDeploy | ApiKeyScopes.AppsRead | ApiKeyScopes.AppsLogs;
        var allowed = (rule.Method, rule.Route) is ("POST", "/apps/{app}/blobs/missing") or ("PUT", "/apps/{app}/blobs/{sha256}");
        if (grant.PreviewKey is { } previewKey)
        {
            allowed |= (rule.Method, rule.Route) is ("POST", "/apps/{app}/previews") or ("POST", "/apps/{app}/previews/data")
                || ((rule.Method, rule.Route) is ("DELETE", "/apps/{app}/previews/keys/{key}") && context.Request.RouteValues["key"]?.ToString() == previewKey);
            context.Items[PreviewItem] = new GitHubPreview(previewKey, trust.PreviewData, trust.PreviewSecrets);
        }
        else
        {
            allowed |= (rule.Method, rule.Route) is ("POST", "/apps/{app}/releases") or ("PUT", "/apps/{app}/releases/{version}/symbols")
                or ("GET", "/apps/{app}") or ("POST", "/apps/{app}/rollback") or ("POST", "/apps/{app}/requirements")
                || ((rule.Method, rule.Route) is ("GET", "/apps/{app}/logs") && context.Request.Query["level"].ToString() == "error");
        }
        if (!allowed || !rule.Allows(scope)) { return denied; }
        return new AuthenticatedApiKey(trust.Id, trust.ProjectId, "GitHub Actions", scope);
    }
}
