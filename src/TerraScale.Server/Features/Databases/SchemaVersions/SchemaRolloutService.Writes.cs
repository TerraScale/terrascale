using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public sealed partial class SchemaRolloutService
{
    private readonly record struct WriteTarget(string Template, int Version);

    private readonly record struct EnsureStamp(string DatabaseId, DateTimeOffset CreatedAt, string? Template, int? Version, string? State)
    {
        public static EnsureStamp Of(DatabaseInfo database) =>
            new(database.Id, database.CreatedAt, database.Tenant?.Template, database.Tenant?.Version, database.Tenant?.State);
    }

    private readonly union FindWriteTargetOutcome(WriteTarget, SchemaRecordAbsent, SchemaVersionStorageFailure);

    public ValueTask<EnsureSchemaTemplateOutcome> EnsureBeforeWriteAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (PlatformIdentity.IsProtectedDatabase(database.ProjectId, database.Name))
        {
            return ValueTask.FromResult<EnsureSchemaTemplateOutcome>(new SchemaTemplateNotBound(database.Name));
        }

        EnsureSubscribed();
        var engineKey = SystemStore.ResolveEngineKey(database.ProjectId, database.Name);
        var stamp = EnsureStamp.Of(database);
        return TryCached(engineKey, stamp) is { } cached
            ? ValueTask.FromResult(cached)
            : EnsureSlowAsync(new ResolvedDatabase(database, engineKey), stamp, cancellationToken);
    }

    public void ForgetDatabase(DatabaseInfo database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _settled.TryRemove(SystemStore.ResolveEngineKey(database.ProjectId, database.Name), out _);
    }

    private EnsureSchemaTemplateOutcome? TryCached(string engineKey, EnsureStamp stamp) =>
        _settled.TryGetValue(engineKey, out var cached) && cached.Stamp == stamp && cached.ExpiresAt > timeProvider.GetUtcNow()
            ? cached.Outcome
            : null;

    private async ValueTask<EnsureSchemaTemplateOutcome> EnsureSlowAsync(ResolvedDatabase target, EnsureStamp stamp, CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(target.EngineKey, cancellationToken);
        if (TryCached(target.EngineKey, stamp) is { } cached)
        {
            return cached;
        }

        var found = await FindWriteTargetAsync(target.Database, cancellationToken);
        var outcome = found switch
        {
            WriteTarget wanted => await EnsureTargetAsync(target, wanted, cancellationToken),
            SchemaRecordAbsent => new SchemaTemplateNotBound(target.Database.Name),
            SchemaVersionStorageFailure failure => new SchemaTemplateFailed(target.Database.Name, string.Empty, 0, failure.Message),
        };
        return Remember(target.EngineKey, stamp, outcome);
    }

    private async ValueTask<FindWriteTargetOutcome> FindWriteTargetAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        var pending = Fresh(await templates.FindPendingAsync(database.ProjectId, database.Id, cancellationToken), database);
        return pending switch
        {
            SchemaRolloutRecord record => new WriteTarget(record.Template, record.Version),
            SchemaRecordAbsent absent => database.Tenant is { Template: { Length: > 0 } template, Version: { } version }
                ? (FindWriteTargetOutcome)new WriteTarget(template, version)
                : absent,
            SchemaVersionStorageFailure failure => failure,
        };
    }

    private async ValueTask<EnsureSchemaTemplateOutcome> EnsureTargetAsync(ResolvedDatabase target, WriteTarget wanted, CancellationToken cancellationToken)
    {
        var database = target.Database;
        var record = Fresh(await templates.GetRecordAsync(database.ProjectId, database.Id, wanted.Template, wanted.Version, cancellationToken), database);
        var settled = record is SchemaRolloutRecord { State: SchemaRolloutStates.Applied }
            && !await RestoredAfterAsync(database, record, cancellationToken);
        if (settled)
        {
            return await ConfirmCurrentAsync(database, wanted, cancellationToken);
        }

        var attempts = record switch
        {
            SchemaRolloutRecord existing => existing.Attempts,
            SchemaRecordAbsent => 0,
            SchemaVersionStorageFailure => -1,
        };
        if (attempts < 0)
        {
            return new SchemaTemplateFailed(database.Name, wanted.Template, wanted.Version, "The rollout record could not be read.");
        }

        var loaded = await templates.GetAsync(database.ProjectId, wanted.Template, wanted.Version, cancellationToken);
        return loaded switch
        {
            StoredSchemaTemplate template => await MigrateAndRecordAsync(target, template, attempts, cancellationToken),
            SchemaTemplateMissing missing => new SchemaTemplateFailed(database.Name, wanted.Template, wanted.Version, missing.Message),
            SchemaVersionStorageFailure failure => new SchemaTemplateFailed(database.Name, wanted.Template, wanted.Version, failure.Message),
        };
    }

    private async ValueTask<EnsureSchemaTemplateOutcome> ConfirmCurrentAsync(DatabaseInfo database, WriteTarget wanted, CancellationToken cancellationToken)
    {
        var catalog = await RecordCatalogAsync(database, wanted.Template, wanted.Version, SchemaRolloutStates.Applied, cancellationToken);
        return catalog switch
        {
            null => new SchemaTemplateCurrent(database.Name, wanted.Template, wanted.Version),
            string error => new SchemaTemplateFailed(database.Name, wanted.Template, wanted.Version, $"The database catalog could not be updated: {error}"),
        };
    }

    private async ValueTask<EnsureSchemaTemplateOutcome> MigrateAndRecordAsync(
        ResolvedDatabase target,
        StoredSchemaTemplate template,
        int attempts,
        CancellationToken cancellationToken)
    {
        var outcome = await MigrateAsync(target, template, cancellationToken);
        var item = await SaveOutcomeAsync(target.Database.ProjectId, template, target.Database, outcome, attempts, cancellationToken);
        return item.State == SchemaRolloutStates.Failed && item.Error is { } error
            ? new SchemaTemplateFailed(target.Database.Name, template.Name, template.Version, error)
            : outcome;
    }

    private EnsureSchemaTemplateOutcome Remember(string engineKey, EnsureStamp stamp, EnsureSchemaTemplateOutcome outcome)
    {
        EnsureSchemaTemplateOutcome? settled = outcome switch
        {
            SchemaTemplateApplied applied => new SchemaTemplateCurrent(applied.Database, applied.Template, applied.Version),
            SchemaTemplateNotBound notBound => notBound,
            SchemaTemplateCurrent current => current,
            SchemaTemplateBlocked blocked => blocked,
            SchemaTemplateFailed => null,
        };
        if (settled is not { } kept)
        {
            return outcome;
        }

        if (_settled.Count >= MaxCachedDatabases)
        {
            _settled.Clear();
        }

        _settled[engineKey] = new CachedEnsure(kept, stamp, timeProvider.GetUtcNow().Add(SettledLifetime));
        return outcome;
    }
}
