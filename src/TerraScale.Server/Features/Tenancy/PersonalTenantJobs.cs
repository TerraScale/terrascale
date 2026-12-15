using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed class PersonalTenantJobs(DocumentEngine engine, TimeProvider timeProvider) : IServerInitializer
{
    public const string JobsCollection = "personal_tenant_jobs";
    public const string ProgressCollection = "personal_tenant_progress";
    public const string PendingState = "pending";
    public const string RetryingState = "retrying";
    public const string BlockedState = "blocked";

    private const string ConsoleBackfillId = "console_backfill";
    private const string ProjectField = "project_id";
    private const string AppField = "app_id";
    private const string UserField = "user_id";
    private const string DisplayNameField = "display_name";
    private const string EmailField = "email";
    private const string StateField = "state";
    private const string ReasonField = "reason";
    private const string AttemptsField = "attempts";
    private const string NextAttemptField = "next_attempt_ms";
    private const string CursorField = "cursor";
    private const string CompletedField = "completed";
    private const int MaxReasonLength = 512;

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetry = TimeSpan.FromHours(1);
    private static readonly TimeSpan BlockedRetry = TimeSpan.FromHours(6);

    private readonly union AttemptCount(int, SystemStorageError);

    int IServerInitializer.Order => 2;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await EnsureSchemaAsync(cancellationToken) switch
        {
            PersonalTenantJobsReady => new StartupReady(),
            SystemStorageError error => new StartupFailed(nameof(PersonalTenantJobs), error.Message),
        };

    internal TransactionOperation RegistrationJob(PersonalTenantSignal signal) =>
        new(TransactionOpKind.Create, JobsCollection, PersonalTenants.TenantIdOf(signal),
            Payload(signal, PendingState, null, 0, timeProvider.GetUtcNow().ToUnixTimeMilliseconds()));

    private async ValueTask<PersonalTenantSchemaOutcome> EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        CreateCollectionRequest[] requests =
        [
            new(
                JobsCollection,
                CollectionMode.Schema,
                [
                    new FieldDefinition(ProjectField, FieldType.Ref, Required: true, RefCollection: SystemStore.ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                    new FieldDefinition(AppField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 128),
                    new FieldDefinition(UserField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 128),
                    new FieldDefinition(DisplayNameField, FieldType.Text, MaxLength: TenancyRules.MaxDisplayNameLength),
                    new FieldDefinition(EmailField, FieldType.Text, MaxLength: 254),
                    new FieldDefinition(StateField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 16),
                    new FieldDefinition(ReasonField, FieldType.Text, MaxLength: MaxReasonLength),
                    new FieldDefinition(AttemptsField, FieldType.Whole, Required: true),
                    new FieldDefinition(NextAttemptField, FieldType.Whole, Required: true),
                ],
                [new IndexDefinition("personal_job_due", [NextAttemptField])]),
            new(
                ProgressCollection,
                CollectionMode.Schema,
                [
                    new FieldDefinition(CursorField, FieldType.Text, MaxLength: 4096),
                    new FieldDefinition(CompletedField, FieldType.Bool, Required: true),
                ]),
        ];
        foreach (var request in requests)
        {
            var created = await engine.CreateCollectionAsync(SystemStore.SystemDb, request, cancellationToken);
            SystemStorageError? failure = created switch
            {
                CollectionDefinition => null,
                CollectionAlreadyExists => null,
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (failure is { } error)
            {
                return error;
            }
        }

        return new PersonalTenantJobsReady();
    }

    public async ValueTask<PersonalTenantJobWriteOutcome> RecordAsync(
        string tenantId,
        PersonalTenantSignal signal,
        PersonalTenantRetry retry,
        CancellationToken cancellationToken)
    {
        var previous = await AttemptsAsync(tenantId, cancellationToken);
        return previous switch
        {
            int attempts => await SaveAsync(tenantId, signal, retry, attempts + 1, cancellationToken),
            SystemStorageError error => error,
        };
    }

    public async ValueTask<PersonalTenantJobWriteOutcome> ClearAsync(string tenantId, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, JobsCollection, tenantId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new PersonalTenantJobSaved(),
            DocumentNotFound => new PersonalTenantJobSaved(),
            CollectionNotFound => new PersonalTenantJobSaved(),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<PersonalTenantJobsOutcome> DueAsync(int limit, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var found = await engine.QueryAsync(
            SystemStore.SystemDb,
            JobsCollection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Lte, NextAttemptField, JsonSerializer.SerializeToElement(now, ServerJson.Options)),
                Sort: [new SortSpec(NextAttemptField)],
                Limit: limit,
                IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            QueryResponse page => (PersonalTenantJobsOutcome)page.Items.Select(ToJob).ToArray(),
            CollectionNotFound => (PersonalTenantJobsOutcome)Array.Empty<PersonalTenantJob>(),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<PersonalTenantJobLookup> GetAsync(string tenantId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, JobsCollection, tenantId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => ToJob(doc),
            DocumentNotFound => new SystemNotFound("No provisioning issue was found."),
            CollectionNotFound => new SystemNotFound("No provisioning issue was found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<PersonalTenantJobPageOutcome> PageAsync(string projectId, int limit, string? cursor, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            SystemStore.SystemDb,
            JobsCollection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, ProjectField, JsonSerializer.SerializeToElement(projectId, ServerJson.Options)),
                Sort: [new SortSpec("id")],
                Limit: limit,
                Cursor: cursor,
                IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            QueryResponse page => new PersonalTenantJobPage(
                [.. page.Items.Select(ToJob)],
                page.Items.Count == limit ? page.NextCursor : null),
            CollectionNotFound => new PersonalTenantJobPage([], null),
            EngineValidationFailure => cursor is null
                ? new SystemStorageError("Could not list provisioning issues.")
                : new SystemValidation("cursor is invalid."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<PersonalTenantJobReviveOutcome> ReviveAsync(PersonalTenantJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var now = timeProvider.GetUtcNow();
        if (job.State == PendingState && job.NextAttemptAt <= now)
        {
            return new PersonalTenantJobRevived(job, false);
        }

        var revived = job with { State = PendingState, NextAttemptAt = DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds()) };
        var payload = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            [StateField] = PendingState,
            [NextAttemptField] = now.ToUnixTimeMilliseconds(),
        });
        var written = await engine.UpdateDocumentAsync(SystemStore.SystemDb, JobsCollection, job.TenantId, payload, true, cancellationToken);
        return written switch
        {
            StoredDocument => new PersonalTenantJobRevived(revived, true),
            DocumentNotFound => new SystemNotFound("No provisioning issue was found."),
            CollectionNotFound => new SystemNotFound("No provisioning issue was found."),
            ForeignKeyFailure => new SystemNotFound("No provisioning issue was found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<PersonalBackfillOutcome> ConsoleBackfillAsync(CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, ProgressCollection, ConsoleBackfillId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => new PersonalBackfillProgress(
                SystemDocuments.ReadString(doc, CursorField),
                doc.Data.TryGetValue(CompletedField, out var completed) && completed.ValueKind == JsonValueKind.True),
            DocumentNotFound => new PersonalBackfillProgress(null, false),
            CollectionNotFound => new PersonalBackfillProgress(null, false),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<PersonalTenantJobWriteOutcome> SaveConsoleBackfillAsync(PersonalBackfillProgress progress, CancellationToken cancellationToken)
    {
        var payload = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            [CursorField] = progress.Cursor,
            [CompletedField] = progress.Completed,
        });
        var written = await engine.UpsertDocumentAsync(SystemStore.SystemDb, ProgressCollection, ConsoleBackfillId, payload, cancellationToken);
        return Saved(written);
    }

    private async ValueTask<AttemptCount> AttemptsAsync(string tenantId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, JobsCollection, tenantId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => (int)Math.Clamp(SystemDocuments.ReadLong(doc, AttemptsField), 0, int.MaxValue - 1),
            DocumentNotFound => 0,
            CollectionNotFound => 0,
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PersonalTenantJobWriteOutcome> SaveAsync(
        string tenantId,
        PersonalTenantSignal signal,
        PersonalTenantRetry retry,
        int attempts,
        CancellationToken cancellationToken)
    {
        var next = timeProvider.GetUtcNow().Add(Delay(retry, attempts)).ToUnixTimeMilliseconds();
        var payload = Payload(signal, retry.Blocked ? BlockedState : RetryingState, PersonalIssueReasons.Encode(retry.Public), attempts, next);
        var written = await engine.UpsertDocumentAsync(SystemStore.SystemDb, JobsCollection, tenantId, payload, cancellationToken);
        return written is ForeignKeyFailure ? new PersonalTenantJobSaved() : Saved(written);
    }

    private static JsonElement Payload(PersonalTenantSignal signal, string state, string? reason, int attempts, long next) =>
        SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            [ProjectField] = signal.ProjectId,
            [AppField] = signal.AppId,
            [UserField] = signal.UserId,
            [DisplayNameField] = Truncate(signal.DisplayName, TenancyRules.MaxDisplayNameLength),
            [EmailField] = signal.Email is { Length: <= 254 } email ? email : null,
            [StateField] = state,
            [ReasonField] = reason,
            [AttemptsField] = attempts,
            [NextAttemptField] = next,
        });

    private static PersonalTenantJobWriteOutcome Saved(WriteDocumentOutcome written) => written switch
    {
        StoredDocument => new PersonalTenantJobSaved(),
        CollectionNotFound nf => new SystemStorageError(nf.Name),
        DocumentNotFound nf => new SystemStorageError(nf.Id),
        EngineValidationFailure v => new SystemStorageError(v.Message),
        UniqueConstraintFailure u => new SystemStorageError(u.Detail),
        ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
        StorageFailure s => new SystemStorageError(s.Detail),
    };

    private static TimeSpan Delay(PersonalTenantRetry retry, int attempts)
    {
        if (retry.Blocked)
        {
            return BlockedRetry;
        }

        var exponent = Math.Min(attempts - 1, 10);
        var delay = FirstRetry * Math.Pow(2, exponent);
        return delay < MaxRetry ? delay : MaxRetry;
    }

    private static PersonalTenantJob ToJob(StoredDocument doc) =>
        new PersonalTenantJob(
            doc.Id,
            new PersonalTenantSignal(
                SystemDocuments.ReadRequiredString(doc, ProjectField),
                SystemDocuments.ReadRequiredString(doc, AppField),
                SystemDocuments.ReadRequiredString(doc, UserField),
                SystemDocuments.ReadRequiredString(doc, DisplayNameField),
                SystemDocuments.ReadString(doc, EmailField)),
            (int)Math.Clamp(SystemDocuments.ReadLong(doc, AttemptsField), 0, int.MaxValue))
        {
            State = SystemDocuments.ReadString(doc, StateField) is { Length: > 0 } state ? state : PendingState,
            Reason = SystemDocuments.ReadString(doc, ReasonField),
            NextAttemptAt = DateTimeOffset.FromUnixTimeMilliseconds(
                Math.Clamp(SystemDocuments.ReadLong(doc, NextAttemptField), 0, DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())),
        };

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
