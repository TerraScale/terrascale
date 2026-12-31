using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public sealed partial class SchemaRolloutService(
    DocumentEngine engine,
    ReplicationCoordinator coordinator,
    SystemStore systemStore,
    SchemaTemplateStore templates,
    StrongAuthority strong,
    PeerDiscovery peers,
    TenantAuthorityClient peerClient,
    ServerConfig config,
    CloudflarePurgeQueue purgeQueue,
    TimeProvider timeProvider,
    ILogger<SchemaRolloutService> logger) : IDisposable
{
    public const int MaxBatch = 25;
    public const int MaxDatabaseNameLength = 128;

    private const int NamedBlockers = 3;
    internal const string BlockedPrefix = "blocked: ";

    private const int MaxCachedDatabases = 100_000;
    private static readonly TimeSpan SettledLifetime = TimeSpan.FromSeconds(60);

    private readonly KeyedGatePool _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedEnsure> _settled = new(StringComparer.Ordinal);

    private readonly record struct CachedEnsure(EnsureSchemaTemplateOutcome Outcome, EnsureStamp Stamp, DateTimeOffset ExpiresAt);

    private readonly record struct ResolvedDatabase(DatabaseInfo Database, string EngineKey);

    private readonly union ResolveDatabaseOutcome(ResolvedDatabase, SchemaRolloutItem);

    public void Dispose()
    {
        DisposeSubscriptions();
        _gates.Dispose();
    }

    public async ValueTask<SchemaRolloutOutcome> RunAsync(string projectId, SchemaRolloutRequest? request, CancellationToken cancellationToken)
    {
        if (ValidateRequest(request) is { } invalid)
        {
            return invalid;
        }

        var accepted = request!;
        if (accepted.Preview || await GroupByOwnerAsync(projectId, accepted.Databases, cancellationToken) is not { Count: > 0 } elsewhere)
        {
            return await RunHereAsync(projectId, accepted, cancellationToken);
        }

        var results = new Dictionary<string, SchemaRolloutItem>(StringComparer.Ordinal);
        foreach (var (peer, names) in elsewhere)
        {
            foreach (var item in (await peerClient.SendRolloutAsync(peer, new OwnedSchemaRollout(projectId, accepted with { Databases = names }), cancellationToken)).Items)
            {
                results[item.Database] = item;
            }
        }

        var forwarded = elsewhere.SelectMany(static group => group.Value).ToHashSet(StringComparer.Ordinal);
        string[] local = [.. accepted.Databases.Where(name => !forwarded.Contains(name))];
        if (local.Length > 0)
        {
            var here = await RunHereAsync(projectId, accepted with { Databases = local }, cancellationToken);
            if (here is not SchemaRolloutResult done)
            {
                return here;
            }

            foreach (var item in done.Items)
            {
                results[item.Database] = item;
            }
        }

        return new SchemaRolloutResult([.. accepted.Databases.Select(name => results.GetValueOrDefault(name)
            ?? Item(name, SchemaRolloutStates.Failed, [], "The server that owns this database could not be reached. Retry the rollout."))]);
    }

    private async ValueTask<Dictionary<PeerDescriptor, List<string>>> GroupByOwnerAsync(string projectId, IReadOnlyList<string> databases, CancellationToken cancellationToken)
    {
        var groups = new Dictionary<PeerDescriptor, List<string>>();
        foreach (var name in databases)
        {
            if (await systemStore.GetDatabaseByNameAsync(projectId, name, cancellationToken) is not DatabaseInfo { IsStrong: true } database
                || await strong.QueueOwnerNodeAsync(database, cancellationToken) is not { } owner
                || peers.Find(owner) is not { } peer)
            {
                continue;
            }

            if (!groups.TryGetValue(peer, out var names))
            {
                groups[peer] = names = [];
            }

            names.Add(name);
        }

        return groups;
    }

    internal async ValueTask<SchemaRolloutOutcome> RunHereAsync(string projectId, SchemaRolloutRequest accepted, CancellationToken cancellationToken)
    {
        var loaded = await templates.GetAsync(projectId, accepted.Template, accepted.Version, cancellationToken);
        return loaded switch
        {
            StoredSchemaTemplate template => await RunBatchAsync(projectId, template, accepted, cancellationToken),
            SchemaTemplateMissing missing => missing,
            SchemaVersionStorageFailure failure => failure,
        };
    }

    private static SchemaTemplateInvalid? ValidateRequest(SchemaRolloutRequest? request)
    {
        if (request is null || !Identifiers.IsValidName(request.Template) || request.Version is < 1 or > SchemaTemplateValidator.MaxVersion)
        {
            return new SchemaTemplateInvalid("A rollout requires a valid template name and version.");
        }

        if (request.Databases is not { Count: > 0 and <= MaxBatch } databases)
        {
            return new SchemaTemplateInvalid($"A rollout lists between 1 and {MaxBatch} databases. Split larger rollouts into batches.");
        }

        if (databases.Any(static name => name is not { Length: > 0 and <= MaxDatabaseNameLength }))
        {
            return new SchemaTemplateInvalid($"Every database name must be 1 to {MaxDatabaseNameLength} characters.");
        }

        return databases.Distinct(StringComparer.Ordinal).Count() == databases.Count
            ? null
            : new SchemaTemplateInvalid("Each database may appear only once in a rollout.");
    }

    private async ValueTask<SchemaRolloutOutcome> RunBatchAsync(
        string projectId,
        StoredSchemaTemplate template,
        SchemaRolloutRequest request,
        CancellationToken cancellationToken)
    {
        var items = new List<SchemaRolloutItem>(request.Databases.Count);
        foreach (var name in request.Databases)
        {
            var resolved = await ResolveAsync(projectId, name, cancellationToken);
            items.Add(resolved switch
            {
                ResolvedDatabase database when request.Preview => await CheckHereAsync(template, database, await PreviewAsync(projectId, template, database, cancellationToken), cancellationToken),
                ResolvedDatabase database => await CheckHereAsync(template, database, await ApplyAsync(projectId, template, database, cancellationToken), cancellationToken),
                SchemaRolloutItem rejected => rejected,
            });
        }

        return new SchemaRolloutResult(items);
    }

    private async ValueTask<SchemaRolloutItem> CheckHereAsync(
        StoredSchemaTemplate template,
        ResolvedDatabase target,
        SchemaRolloutItem item,
        CancellationToken cancellationToken) =>
        item.State is SchemaRolloutStates.Applied or SchemaRolloutStates.Current
            && engine.DatabaseExists(target.EngineKey)
            && await SchemaPlanner.PlanAsync(engine, target.EngineKey, template.Collections, cancellationToken) is SchemaPlan { IsCurrent: true }
                ? item with { Complete = true }
                : item;

    private async ValueTask<ResolveDatabaseOutcome> ResolveAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsHiddenDatabase(projectId, name))
        {
            return Item(name, SchemaRolloutStates.Blocked, [], "Platform databases cannot receive schema templates.");
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(projectId, name, cancellationToken);
        return lookup switch
        {
            DatabaseInfo database when !DatabaseReadiness.IsReady(database) => Item(name, SchemaRolloutStates.Blocked, [], DatabaseReadiness.Message),
            DatabaseInfo database when !DatabaseRegions.AllowsRegion(database.Regions, config.Region) => Item(
                name,
                SchemaRolloutStates.Failed,
                [],
                $"Database '{name}' is hosted in region(s) {string.Join(", ", database.Regions)}. Run this rollout against one of those regions."),
            DatabaseInfo database => new ResolvedDatabase(database, SystemStore.ResolveEngineKey(projectId, database.Name)),
            SystemNotFound => Item(name, SchemaRolloutStates.Failed, [], $"Database '{name}' was not found in this project."),
            SystemStorageError failure => Item(name, SchemaRolloutStates.Failed, [], failure.Message),
        };
    }

    private async ValueTask<SchemaRolloutItem> PreviewAsync(
        string projectId,
        StoredSchemaTemplate template,
        ResolvedDatabase target,
        CancellationToken cancellationToken)
    {
        var name = target.Database.Name;
        var local = engine.DatabaseExists(target.EngineKey);
        var record = Fresh(await templates.GetRecordAsync(projectId, target.Database.Id, template.Name, template.Version, cancellationToken), target.Database);
        var known = record switch
        {
            SchemaRolloutRecord applied when applied.State == SchemaRolloutStates.Applied => Item(name, SchemaRolloutStates.Applied, applied.Changes, null),
            SchemaRolloutRecord pending when pending.State == SchemaRolloutStates.Pending && !local => Item(name, SchemaRolloutStates.Pending, ["applies on the database's first write"], null),
            SchemaRolloutRecord => (SchemaRolloutItem?)null,
            SchemaRecordAbsent => null,
            SchemaVersionStorageFailure failure => Item(name, SchemaRolloutStates.Failed, [], failure.Message),
        };
        if (known is { } settled && !await RestoredAfterAsync(target.Database, record, cancellationToken))
        {
            return settled;
        }

        if (!local)
        {
            return Item(name, SchemaRolloutStates.Pending, ["database is not loaded on this node; its changes are computed when the rollout is applied or on its first write"], null);
        }

        var planned = await SchemaPlanner.PlanAsync(engine, target.EngineKey, template.Collections, cancellationToken);
        return planned switch
        {
            SchemaPlan plan when plan.Blockers.Count > 0 => Item(name, SchemaRolloutStates.Blocked, plan.Describe(), ReviewMessage(plan)),
            SchemaPlan plan when plan.Steps.Count == 0 => Item(name, SchemaRolloutStates.Current, plan.Describe(), null),
            SchemaPlan plan => Item(name, SchemaRolloutStates.Planned, plan.Describe(), null),
            SchemaPlanFailure failure => Item(name, SchemaRolloutStates.Failed, [], failure.Message),
        };
    }

    private async ValueTask<SchemaRolloutItem> ApplyAsync(
        string projectId,
        StoredSchemaTemplate template,
        ResolvedDatabase target,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(target.EngineKey, cancellationToken);
        _settled.TryRemove(target.EngineKey, out _);
        var name = target.Database.Name;
        var record = Fresh(await templates.GetRecordAsync(projectId, target.Database.Id, template.Name, template.Version, cancellationToken), target.Database);
        var attempts = record switch
        {
            SchemaRolloutRecord existing => existing.Attempts,
            SchemaRecordAbsent => 0,
            SchemaVersionStorageFailure => -1,
        };
        var known = record switch
        {
            SchemaRolloutRecord applied when applied.State == SchemaRolloutStates.Applied => Item(name, SchemaRolloutStates.Applied, applied.Changes, null),
            SchemaRolloutRecord => (SchemaRolloutItem?)null,
            SchemaRecordAbsent => null,
            SchemaVersionStorageFailure failure => Item(name, SchemaRolloutStates.Failed, [], failure.Message),
        };
        if (known is { } settled && !await RestoredAfterAsync(target.Database, record, cancellationToken))
        {
            return await ConfirmSettledAsync(target.Database, template, settled, cancellationToken);
        }

        if (target.Database.IsStrong && !await strong.CanWriteSchemaHereAsync(target.Database, cancellationToken))
        {
            return Item(name, SchemaRolloutStates.Failed, [], "The server that owns this database cannot take writes right now. Retry the rollout.");
        }

        if (!engine.DatabaseExists(target.EngineKey) && await IsUnwrittenAsync(target, cancellationToken) is { } unwritten)
        {
            return unwritten switch
            {
                true => await SaveAsync(projectId, template, target.Database, SchemaRolloutStates.Pending, ["applies on the database's first write"], null, attempts, cancellationToken),
                false => Item(name, SchemaRolloutStates.Failed, [], "The database could not be loaded. Retry the rollout."),
            };
        }

        var outcome = await MigrateAsync(target, template, cancellationToken);
        return await SaveOutcomeAsync(projectId, template, target.Database, outcome, attempts, cancellationToken);
    }

    private async ValueTask<SchemaRolloutItem> ConfirmSettledAsync(
        DatabaseInfo database,
        StoredSchemaTemplate template,
        SchemaRolloutItem settled,
        CancellationToken cancellationToken)
    {
        if (settled.State != SchemaRolloutStates.Applied)
        {
            return settled;
        }

        var catalog = await RecordCatalogAsync(database, template.Name, template.Version, SchemaRolloutStates.Applied, cancellationToken);
        return catalog is { } error
            ? Item(database.Name, SchemaRolloutStates.Failed, settled.Changes, $"The database catalog could not be updated: {error}. Retry the rollout.")
            : settled;
    }

    private async ValueTask<bool?> IsUnwrittenAsync(ResolvedDatabase target, CancellationToken cancellationToken)
    {
        if (IsCatalogPending(target.Database) && !coordinator.HoldsCompleteCopy(target.EngineKey))
        {
            return true;
        }

        var engineKey = target.EngineKey;
        var probed = await engine.ListCollectionsAsync(engineKey, cancellationToken);
        return probed switch
        {
            IReadOnlyList<TerraScale.Engine.Schema.CollectionDefinition> when engine.DatabaseExists(engineKey) => null,
            IReadOnlyList<TerraScale.Engine.Schema.CollectionDefinition> => true,
            StorageFailure => false,
        };
    }

    private async ValueTask<EnsureSchemaTemplateOutcome> MigrateAsync(ResolvedDatabase target, StoredSchemaTemplate template, CancellationToken cancellationToken)
    {
        var name = target.Database.Name;
        var planned = IsCatalogPending(target.Database) && !coordinator.HoldsCompleteCopy(target.EngineKey)
            ? SchemaPlanner.PlanFresh(template.Collections)
            : await SchemaPlanner.PlanAsync(engine, target.EngineKey, template.Collections, cancellationToken);
        return planned switch
        {
            SchemaPlan plan when plan.Blockers.Count > 0 => new SchemaTemplateBlocked(name, template.Name, template.Version, plan.Describe()),
            SchemaPlan plan when plan.Steps.Count == 0 => new SchemaTemplateCurrent(name, template.Name, template.Version),
            SchemaPlan plan => await ExecuteAsync(target, template, plan, cancellationToken),
            SchemaPlanFailure failure => new SchemaTemplateFailed(name, template.Name, template.Version, failure.Message),
        };
    }

    private async ValueTask<EnsureSchemaTemplateOutcome> ExecuteAsync(
        ResolvedDatabase target,
        StoredSchemaTemplate template,
        SchemaPlan plan,
        CancellationToken cancellationToken)
    {
        var name = target.Database.Name;
        var applied = await SchemaPlanner.ApplyAsync(engine, target.EngineKey, plan.Steps, cancellationToken);
        if (applied is SchemaStepsApplied done)
        {
            foreach (var collection in done.Collections)
            {
                purgeQueue.EnqueueCollection(target.Database.ProjectId, name, collection);
            }
        }

        return applied switch
        {
            SchemaStepsApplied => await VerifyAsync(target, template, plan, cancellationToken),
            SchemaStepFailed failed => new SchemaTemplateFailed(name, template.Name, template.Version, $"{failed.Step}: {failed.Message}"),
        };
    }

    private async ValueTask<EnsureSchemaTemplateOutcome> VerifyAsync(
        ResolvedDatabase target,
        StoredSchemaTemplate template,
        SchemaPlan plan,
        CancellationToken cancellationToken)
    {
        var name = target.Database.Name;
        var verified = await SchemaPlanner.PlanAsync(engine, target.EngineKey, template.Collections, cancellationToken);
        return verified switch
        {
            SchemaPlan after when after.IsCurrent => new SchemaTemplateApplied(name, template.Name, template.Version, plan.Describe()),
            SchemaPlan => new SchemaTemplateFailed(name, template.Name, template.Version, "The schema changed while the rollout was running. Retry the rollout."),
            SchemaPlanFailure failure => new SchemaTemplateFailed(name, template.Name, template.Version, failure.Message),
        };
    }

    private async ValueTask<SchemaRolloutItem> SaveOutcomeAsync(
        string projectId,
        StoredSchemaTemplate template,
        DatabaseInfo database,
        EnsureSchemaTemplateOutcome outcome,
        int attempts,
        CancellationToken cancellationToken) =>
        outcome switch
        {
            SchemaTemplateNotBound => Item(database.Name, SchemaRolloutStates.Failed, [], "The database has no schema template."),
            SchemaTemplateCurrent => await SaveAsync(projectId, template, database, SchemaRolloutStates.Applied, [], null, attempts, cancellationToken) switch
            {
                SchemaRolloutItem { State: SchemaRolloutStates.Applied } saved => saved with { State = SchemaRolloutStates.Current },
                SchemaRolloutItem other => other,
            },
            SchemaTemplateApplied applied => await SaveAsync(projectId, template, database, SchemaRolloutStates.Applied, applied.Changes, null, attempts + 1, cancellationToken),
            SchemaTemplateBlocked blocked => await SaveAsync(projectId, template, database, SchemaRolloutStates.Blocked, blocked.Changes, ReviewMessage(blocked.Changes), attempts, cancellationToken),
            SchemaTemplateFailed failed => await SaveFailedAsync(projectId, template, database, failed.Message, attempts, cancellationToken),
        };

    private async ValueTask<SchemaRolloutItem> SaveFailedAsync(
        string projectId,
        StoredSchemaTemplate template,
        DatabaseInfo database,
        string message,
        int attempts,
        CancellationToken cancellationToken)
    {
        LogRolloutFailed(logger, database.Name, template.Name, template.Version, message);
        return await SaveAsync(projectId, template, database, SchemaRolloutStates.Failed, [], message, attempts + 1, cancellationToken);
    }

    private async ValueTask<SchemaRolloutItem> SaveAsync(
        string projectId,
        StoredSchemaTemplate template,
        DatabaseInfo database,
        string state,
        IReadOnlyList<string> changes,
        string? error,
        int attempts,
        CancellationToken cancellationToken)
    {
        if (attempts < 0)
        {
            return Item(database.Name, SchemaRolloutStates.Failed, changes, "The rollout record could not be read. Retry the rollout.");
        }

        var saved = await templates.SaveRecordAsync(projectId, database, template.Name, template.Version, state, changes, error, attempts, cancellationToken);
        return saved switch
        {
            SchemaRolloutRecord record => await SettleRecordAsync(database, record, cancellationToken),
            SchemaVersionStorageFailure failure => Item(
                database.Name,
                SchemaRolloutStates.Failed,
                changes,
                $"The {state} result could not be recorded: {failure.Message}. Retry the rollout; completed changes are not repeated."),
        };
    }

    private static string ReviewMessage(SchemaPlan plan) => ReviewMessage(plan.Describe());

    private static string ReviewMessage(IReadOnlyList<string> changes)
    {
        var blocked = changes.Where(static change => change.StartsWith(BlockedPrefix, StringComparison.Ordinal)).Select(static change => change[BlockedPrefix.Length..]).ToArray();
        var more = blocked.Length > NamedBlockers ? $" {blocked.Length - NamedBlockers} more are in changes, marked '{BlockedPrefix.TrimEnd()}'." : string.Empty;
        return $"{blocked.Length} change(s) are destructive or incompatible and need review. Nothing was applied to this database. {string.Join(' ', blocked.Take(NamedBlockers))}{more}";
    }

    private static SchemaRolloutItem Item(string database, string state, IReadOnlyList<string> changes, string? error) =>
        new(database, state, changes, error);

    [LoggerMessage(EventId = 8401, Level = LogLevel.Warning, Message = "Schema template {Template} v{Version} could not be applied to database {Database}: {Reason}")]
    private static partial void LogRolloutFailed(ILogger logger, string database, string template, int version, string reason);
}
