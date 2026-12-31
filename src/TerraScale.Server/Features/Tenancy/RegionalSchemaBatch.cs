using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed record SchemaJobTarget(string Name, string Id, DateTimeOffset CreatedAt);

public sealed record RegionalSchemaBatch(string ProjectId, string JobId, IReadOnlyList<SchemaJobTarget> Targets);

public sealed class RegionalSchemaRunner(
    SchemaRolloutService rollouts,
    PeerDiscovery peers,
    TenantAuthorityClient client,
    SystemStore systemStore,
    ServerConfig config)
{
    public async ValueTask<SchemaRolloutResult> RunAsync(StoredSchemaRolloutJob job, IReadOnlyList<DatabaseInfo> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(targets);
        var results = new Dictionary<string, SchemaRolloutItem>(StringComparer.Ordinal);
        var hosts = peers.GetPeers().OrderBy(static peer => peer.Node, StringComparer.Ordinal).ToArray();
        foreach (var group in targets.GroupBy(db => DatabaseRegions.AllowsRegion(db.Regions, config.Region)
            ? null
            : hosts.FirstOrDefault(peer => DatabaseRegions.AllowsRegion(db.Regions, peer.Region))))
        {
            var batch = new RegionalSchemaBatch(job.ProjectId, job.Id, [.. group.Select(static db => new SchemaJobTarget(db.Name, db.Id, db.CreatedAt))]);
            var output = group.Key is { } peer
                ? await client.SendBatchAsync(peer, batch, ct)
                : await RunHereAsync(job, batch, ct);
            foreach (var item in output.Items)
            {
                results[item.Database] = item;
            }
        }

        return new SchemaRolloutResult([.. targets.Select(db => results.GetValueOrDefault(db.Name) ?? Failed(db.Name))]);
    }

    internal async ValueTask<SchemaRolloutResult> RunHereAsync(StoredSchemaRolloutJob job, RegionalSchemaBatch batch, CancellationToken ct)
    {
        var selector = job.Selector;
        var accepted = new List<string>(batch.Targets.Count);
        var results = new Dictionary<string, SchemaRolloutItem>(StringComparer.Ordinal);
        foreach (var target in batch.Targets)
        {
            var lookup = await systemStore.GetDatabaseByNameAsync(job.ProjectId, target.Name, ct);
            var reason = lookup switch
            {
                DatabaseInfo db when !DatabaseReadiness.IsReady(db) => new SchemaRolloutItem(target.Name, SchemaRolloutStates.Blocked, [], DatabaseReadiness.Message),
                DatabaseInfo db when !DatabaseRegions.AllowsRegion(db.Regions, config.Region) => Failed(target.Name),
                DatabaseInfo db when db.Id == target.Id && db.CreatedAt == target.CreatedAt && Matches(db.Tenant, selector) => null,
                DatabaseInfo or SystemNotFound => new SchemaRolloutItem(target.Name, SchemaRolloutStates.Blocked, [], "Database or schema binding changed."),
                SystemStorageError => Failed(target.Name),
            };
            if (reason is null)
            {
                accepted.Add(target.Name);
            }
            else
            {
                results[target.Name] = reason;
            }
        }

        if (accepted.Count > 0)
        {
            var request = new SchemaRolloutRequest(selector.Template, selector.Version, accepted, selector.Preview);
            IReadOnlyList<SchemaRolloutItem> items = await rollouts.RunAsync(job.ProjectId, request, ct) switch
            {
                SchemaRolloutResult result => result.Items,
                SchemaTemplateInvalid or SchemaTemplateMissing or SchemaVersionStorageFailure => [],
            };
            foreach (var item in items)
            {
                results[item.Database] = item;
            }
        }

        return new SchemaRolloutResult([.. batch.Targets.Select(target => results.GetValueOrDefault(target.Name) ?? Failed(target.Name))]);
    }

    private static bool Matches(TenantDatabaseBinding? db, SchemaRolloutJobRequest selector) =>
        db is { Version: { } version } && db.Template == selector.Template && version <= selector.Version
        && (selector.FromVersion is null || selector.FromVersion == version || selector.Version == version)
        && (selector.Environment is null || selector.Environment == db.Environment)
        && (selector.Service is null || selector.Service == db.Service)
        && (selector.Name is null || db.Name.StartsWith(selector.Name, StringComparison.Ordinal));

    private static SchemaRolloutItem Failed(string name) =>
        new(name, SchemaRolloutStates.Failed, [], "The hosting region could not process this database. Retry when it is available.");
}

public sealed class RegionalSchemaBatchEndpoint(
    PeerAuth peerAuth,
    TenantAuthority authority,
    SchemaRolloutJobStore store,
    RegionalSchemaRunner runner,
    ReplicationCoordinator coordinator) : Endpoint<RegionalSchemaBatch, IResult>
{
    public override void Configure()
    {
        Post("/" + TenantAuthorityClient.SchemaBatchPath);
        AuthenticateInHandler();
        Tags("Tenancy");
        Metadata(new ExcludeFromDescriptionAttribute());
        Accepts<RegionalSchemaBatch>("application/json");
        Produces<SchemaRolloutResult>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(RegionalSchemaBatch request, CancellationToken cancellationToken)
    {
        var node = HttpContext.Request.Headers[PeerAuth.NodeHeaderName].ToString();
        return peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => authority.Resolve() switch
            {
                TenantAuthorityRemote remote when remote.Peer.Node == node => await ExecuteAsync(request, node, cancellationToken),
                TenantAuthorityLocal or TenantAuthorityRemote or TenancyAuthorityUnavailable => Results.StatusCode(StatusCodes.Status403Forbidden),
            },
        };
    }

    private async ValueTask<IResult> ExecuteAsync(RegionalSchemaBatch batch, string node, CancellationToken ct)
    {
        if (batch is not { Targets.Count: > 0 and <= SchemaRolloutService.MaxBatch, ProjectId.Length: > 0, JobId.Length: > 0 }
            || batch.Targets.Any(static target => target is not { Name.Length: > 0, Id.Length: > 0 }))
        {
            return Results.BadRequest();
        }

        if (!await coordinator.PullSystemFromPeerAsync(node, ct))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        return await store.GetJobAsync(batch.ProjectId, batch.JobId, ct) switch
        {
            StoredSchemaRolloutJob job when SchemaRolloutJobStates.IsActive(job.State) =>
                Results.Json(await runner.RunHereAsync(job, batch, ct), ServerJson.Options),
            StoredSchemaRolloutJob or SchemaRolloutJobMissing => Results.Conflict(),
            SchemaVersionStorageFailure => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        };
    }
}
