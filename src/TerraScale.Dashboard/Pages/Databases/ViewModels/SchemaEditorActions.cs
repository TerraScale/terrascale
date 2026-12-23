using TerraScale.Dashboard.Pages.Databases.Models;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed record SchemaImpact(long? Documents, IReadOnlyDictionary<string, long> Values, string? CountError)
{
    public static readonly SchemaImpact Unknown = new(null, new Dictionary<string, long>(StringComparer.Ordinal), null);

    public long? ValuesOf(string field) => Values.TryGetValue(field, out var count) ? count : null;

    public bool Loses(SchemaChange change) => change is { Destructive: true } && (change.LosesValuesOf.Length == 0 || ValuesOf(change.LosesValuesOf) is not 0);

    public bool LosesData(SchemaPlan plan) => plan is not null && plan.Changes.Any(Loses);
}

public enum SchemaStepState
{
    Pending,
    Running,
    Done,
    Failed,
}

public sealed record SchemaApplyProgress(IReadOnlyDictionary<int, SchemaStepState> States, int? FailedChange, string? FailedMessage, bool Finished)
{
    public SchemaStepState StateOf(int change) => States.TryGetValue(change, out var state) ? state : SchemaStepState.Pending;

    public int Done => States.Values.Count(static state => state == SchemaStepState.Done);
}

public sealed record SchemaEditorState(SchemaEdit Edit, SchemaPlan Plan)
{
    public SchemaImpact Impact { get; init; } = SchemaImpact.Unknown;

    public SchemaApplyProgress? Progress { get; init; }

    public string ReviewHash { get; init; } = string.Empty;

    public string? Error { get; init; }

    public string ErrorTarget { get; init; } = string.Empty;

    public bool Stale { get; init; }

    public string? Applied { get; init; }

    public bool ReadOnly { get; init; }

    public static SchemaEditorState For(SchemaEdit edit, CollectionDefinition saved, IReadOnlyList<CollectionDefinition> collections) =>
        new(edit, SchemaPlanner.Plan(edit, saved, collections))
        {
            Stale = edit.Base.Length > 0 && !string.Equals(edit.Base, SchemaEdit.Fingerprint(saved), StringComparison.Ordinal),
        };
}

public readonly record struct SchemaApplied(CollectionDefinition? Collection, int Changes);

public readonly record struct SchemaApplyFailed(int Change, string Message);

public readonly union SchemaApplyOutcome(SchemaApplied, SchemaApplyFailed);

public static class SchemaEditorActions
{
    public static async ValueTask<SchemaImpact> ImpactAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string collection,
        SchemaPlan plan,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(plan);
        var target = sdk.Database(projectId, database).Collection(collection);
        var fields = plan.Changes.Select(static change => change.LosesValuesOf).Where(static field => field.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var total = target.CountAsync(cancellationToken: cancellationToken);
        var counts = fields.Select(field => target.CountAsync(Filter.IsNotNull(field), cancellationToken)).ToArray();
        await Task.WhenAll([total, .. counts]);
        string? error = null;
        long? documents = (await total) switch
        {
            long count => count,
            ApiFailure failure => Fail(failure, ref error),
        };
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < fields.Length; i++)
        {
            switch (await counts[i])
            {
                case long count:
                    values[fields[i]] = count;
                    break;
                case ApiFailure failure:
                    Fail(failure, ref error);
                    break;
            }
        }

        return new SchemaImpact(documents, values, error);
    }

    private static long? Fail(ApiFailure failure, ref string? error)
    {
        error ??= $"Document counts are unavailable ({failure.Message}). The changes below are still exact; only the numbers are missing.";
        return null;
    }

    public static async ValueTask<SchemaApplyOutcome> ApplyAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string collection,
        SchemaPlan plan,
        Func<SchemaApplyProgress, ValueTask> progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(progress);
        var db = sdk.Database(projectId, database);
        var target = db.Collection(collection);
        var states = plan.Changes.ToDictionary(static change => change.Id, static _ => SchemaStepState.Pending);
        var remaining = plan.Calls.GroupBy(static call => call.Change).ToDictionary(static group => group.Key, static group => group.Count());
        CollectionDefinition? latest = null;
        foreach (var call in plan.Calls)
        {
            states[call.Change] = SchemaStepState.Running;
            await progress(new SchemaApplyProgress(new Dictionary<int, SchemaStepState>(states), null, null, false));
            var failure = await RunAsync(db, target, collection, call.Action, cancellationToken);
            switch (failure)
            {
                case CollectionDefinition updated:
                    latest = updated;
                    break;
                case DeletedResponse:
                    break;
                case ApiFailure failed:
                    states[call.Change] = SchemaStepState.Failed;
                    var message = Explain(failed);
                    await progress(new SchemaApplyProgress(new Dictionary<int, SchemaStepState>(states), call.Change, message, true));
                    return new SchemaApplyFailed(call.Change, message);
            }

            remaining[call.Change]--;
            if (remaining[call.Change] == 0)
            {
                states[call.Change] = SchemaStepState.Done;
            }
        }

        await progress(new SchemaApplyProgress(new Dictionary<int, SchemaStepState>(states), null, null, true));
        return new SchemaApplied(latest, plan.Changes.Count);
    }

    private static async ValueTask<SchemaCallResult> RunAsync(DatabaseClient db, CollectionClient target, string collection, SchemaCallAction action, CancellationToken cancellationToken) =>
        action switch
        {
            DropRelationCall drop => await db.DropRelationAsync(collection, drop.Name, cancellationToken) switch
            {
                CollectionDefinition updated => updated,
                ApiFailure failure => failure,
            },
            DropIndexCall drop => await target.DropIndexAsync(drop.Name, cancellationToken) switch
            {
                DeletedResponse deleted => deleted,
                ApiFailure failure => failure,
            },
            DropFieldCall drop => await db.DropFieldAsync(collection, drop.Name, cancellationToken) switch
            {
                CollectionDefinition updated => updated,
                ApiFailure failure => failure,
            },
            AddFieldCall add => await target.AddFieldAsync(add.Field, cancellationToken) switch
            {
                CollectionDefinition updated => updated,
                ApiFailure failure => failure,
            },
            CreateIndexCall create => await target.CreateIndexAsync(create.Name, create.Fields, create.Unique, cancellationToken) switch
            {
                CollectionDefinition updated => updated,
                ApiFailure failure => failure,
            },
            AddRelationCall add => await target.AddRelationAsync(add.Relation, cancellationToken) switch
            {
                CollectionDefinition updated => updated,
                ApiFailure failure => failure,
            },
        };

    public static string Explain(ApiFailure failure)
    {
        var message = failure.Message.TrimEnd('.');
        var duplicate = message.Contains("unique", StringComparison.OrdinalIgnoreCase);
        return failure switch
        {
            Conflict when duplicate => $"{message}. Two or more documents share a value, so it can't be unique. Remove the duplicates in Documents, or untick Unique.",
            Conflict => $"{message}.",
            ValidationFailed when duplicate => $"{message}. Two or more documents share a value, so it can't be unique. Remove the duplicates in Documents, or untick Unique.",
            ValidationFailed => $"{message}.",
            Forbidden => $"{message}. Ask a project admin for the Member role or higher to change the schema.",
            Unauthorized => $"{message}. Sign in again, then apply the remaining changes.",
            PlanLimitExceeded => $"{message}. Upgrade the plan or remove something first.",
            NotFound => $"{message}. Someone may have changed this collection. Reload to see the latest schema; your remaining changes stay here.",
            PayloadTooLarge => $"{message}.",
            RateLimited => $"{message}. Wait a moment and apply again. Nothing after this step was changed.",
            ServiceUnavailable or ServerFailure or UnexpectedResponse or TransportFailure => $"{message}. Nothing after this step was changed. Try again in a moment.",
            RequestTimedOut timedOut when timedOut.OutcomeUnknown => $"{message}. This step may or may not have finished. Reload to see the latest schema before you apply again.",
            RequestTimedOut => $"{message}. Nothing after this step was changed. Try again in a moment.",
        };
    }
}

public readonly union SchemaCallResult(CollectionDefinition, DeletedResponse, ApiFailure);
