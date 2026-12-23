using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public readonly record struct TransferStoreReady;

public readonly union TransferStoreInitOutcome(TransferStoreReady, SystemStorageError);

public readonly union TransferCountOutcome(long, SystemStorageError);

public sealed partial class TransferStore(DocumentEngine engine, TimeProvider timeProvider) : IServerInitializer
{
    public const string Collection = "project_transfers";
    public const string BlocksCollection = "transfer_blocks";
    public const string ReviewsCollection = "inherited_access_reviews";

    private const int PageSize = 200;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            TransferStoreReady => new StartupReady(),
            SystemStorageError failure => new StartupFailed("Project transfer store", failure.Message),
        };

    public async ValueTask<TransferStoreInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        foreach (var definition in Definitions())
        {
            var outcome = await engine.CreateCollectionAsync(SystemStore.SystemDb, definition, cancellationToken);
            var failure = outcome switch
            {
                CollectionDefinition => (SystemStorageError?)null,
                CollectionAlreadyExists => null,
                EngineValidationFailure v => new SystemStorageError($"System schema invalid for '{definition.Name}': {v.Message}"),
                StorageFailure s => new SystemStorageError($"System storage failed for '{definition.Name}': {s.Detail}"),
            };
            if (failure is { } stop)
            {
                return stop;
            }
        }

        return new TransferStoreReady();
    }

    private static IEnumerable<CreateCollectionRequest> Definitions()
    {
        yield return new CreateCollectionRequest(
            Collection,
            CollectionMode.Schema,
            [
                Text("project_id", required: true),
                Text("project_name", required: true),
                Text("kind", required: true),
                Text("state", required: true),
                Text("from_user", required: true),
                Text("from_name", required: true),
                Text("to_email", required: true),
                Text("to_user"),
                Text("previous_owner_role", required: true),
                Text("note"),
                new FieldDefinition("personal", FieldType.Bool),
                new FieldDefinition("created_at", FieldType.DateTime, Required: true),
                new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
                new FieldDefinition("accepted_at", FieldType.DateTime),
                new FieldDefinition("switch_at", FieldType.DateTime),
                new FieldDefinition("fence_start", FieldType.DateTime),
                new FieldDefinition("switched_at", FieldType.DateTime),
                Text("lagging_nodes"),
                Text("accepted_costs"),
                new FieldDefinition("caught_up_at", FieldType.DateTime),
                new FieldDefinition("ended_at", FieldType.DateTime),
                new FieldDefinition("hold_hours", FieldType.Whole),
                new FieldDefinition("reschedules", FieldType.Whole),
                Text("reschedule_reason"),
                Text("new_name"),
                new FieldDefinition("version", FieldType.Whole, Required: true),
                Text("cancel_token_hash"),
                Text("block_token_hash"),
                Text("cancel_token_secret"),
                Text("admin_actor"),
                Text("admin_reason"),
                Text("admin_proof"),
                new FieldDefinition("keep_plan_override", FieldType.Bool),
                Text("followups"),
                Text("snapshot_json"),
                Text("reminded"),
            ],
            [
                new IndexDefinition("transfer_project_state", ["project_id", "state"]),
                new IndexDefinition("transfer_to_state", ["to_email", "state"]),
                new IndexDefinition("transfer_from_state", ["from_user", "state"]),
                new IndexDefinition("transfer_state_switch", ["state", "switch_at"]),
                new IndexDefinition("transfer_cancel_token", ["cancel_token_hash"]),
            ]);
        yield return new CreateCollectionRequest(
            BlocksCollection,
            CollectionMode.Schema,
            [
                Text("email_hash", required: true, unique: true),
                new FieldDefinition("created_at", FieldType.DateTime, Required: true),
            ]);
        yield return new CreateCollectionRequest(
            ReviewsCollection,
            CollectionMode.Schema,
            [
                Text("project_id", required: true),
                Text("transfer_id", required: true),
                Text("item_kind", required: true),
                Text("item_id", required: true),
                Text("decision"),
                new FieldDefinition("revoke_at", FieldType.DateTime),
                Text("reviewed_by", required: true),
                new FieldDefinition("reviewed_at", FieldType.DateTime, Required: true),
            ],
            [
                new IndexDefinition("inherited_review_item", ["transfer_id", "item_kind", "item_id"], Unique: true),
                new IndexDefinition("inherited_review_project", ["project_id"]),
            ]);
    }

    private static FieldDefinition Text(string name, bool required = false, bool unique = false) =>
        new(name, FieldType.Text, Required: required, Unique: unique);

    public async ValueTask<TransferLookupOutcome> GetAsync(string transferId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(transferId))
        {
            return new TransferNotFound("Transfer not found.");
        }

        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, transferId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => ToTransfer(doc),
            DocumentNotFound => new TransferNotFound("Transfer not found."),
            CollectionNotFound => new TransferNotFound("Transfer not found."),
            EngineValidationFailure => new TransferNotFound("Transfer not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<string?> CancelSecretAsync(string transferId, CancellationToken cancellationToken) =>
        await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, transferId, cancellationToken: cancellationToken) switch
        {
            StoredDocument doc when doc.Data.TryGetValue("cancel_token_secret", out var secret) && secret.ValueKind == JsonValueKind.String => secret.GetString(),
            StoredDocument => null,
            DocumentNotFound => null,
            CollectionNotFound => null,
            EngineValidationFailure => null,
            StorageFailure => null,
        };

    public ValueTask<TransferListOutcome> ListOpenForProjectAsync(string projectId, CancellationToken cancellationToken) =>
        ListAsync(And(Eq("project_id", projectId), OpenStates()), cancellationToken);

    public ValueTask<TransferListOutcome> ListForProjectAsync(string projectId, CancellationToken cancellationToken) =>
        ListAsync(Eq("project_id", projectId), cancellationToken);

    public ValueTask<TransferListOutcome> ListFromUserAsync(string userId, CancellationToken cancellationToken) =>
        ListAsync(Eq("from_user", userId), cancellationToken);

    public ValueTask<TransferListOutcome> ListToEmailAsync(string email, CancellationToken cancellationToken) =>
        ListAsync(Eq("to_email", email), cancellationToken);

    public ValueTask<TransferListOutcome> ListOpenAsync(CancellationToken cancellationToken) =>
        ListAsync(OpenStates(), cancellationToken);

    public ValueTask<TransferListOutcome> ListCompletedForProjectAsync(string projectId, CancellationToken cancellationToken) =>
        ListAsync(And(Eq("project_id", projectId), Eq("state", TransferStates.Completed)), cancellationToken);

    public ValueTask<TransferListOutcome> ListCompletedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
        ListAsync(
            And(Eq("state", TransferStates.Completed), new FilterNode(FilterOperator.Gte, "switched_at", SystemDocuments.ToElement(SystemDocuments.Timestamp(since)))),
            cancellationToken);

    public async ValueTask<TransferLookupOutcome> FindByTokenHashAsync(string field, string hash, CancellationToken cancellationToken)
    {
        var listed = await ListAsync(Eq(field, hash), cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectTransfer> { Count: > 0 } items => items[0],
            IReadOnlyList<ProjectTransfer> => new TransferNotFound("This link is not valid any more."),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<TransferCountOutcome> CountCreatedSinceAsync(string fromUser, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var filter = And(Eq("from_user", fromUser), new FilterNode(FilterOperator.Gte, "created_at", SystemDocuments.ToElement(SystemDocuments.Timestamp(since))));
        var counted = await engine.CountDocumentsAsync(SystemStore.SystemDb, Collection, filter, cancellationToken);
        return counted switch
        {
            long total => total,
            CollectionNotFound => 0L,
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<bool?> IsBlockedAsync(string emailHash, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            SystemStore.SystemDb,
            BlocksCollection,
            new QueryRequest(Where: Eq("email_hash", emailHash), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            QueryResponse r => r.Items.Count > 0,
            CollectionNotFound => false,
            EngineValidationFailure => null,
            StorageFailure => null,
        };
    }

    private async ValueTask<TransferListOutcome> ListAsync(FilterNode filter, CancellationToken cancellationToken)
    {
        var items = new List<ProjectTransfer>();
        var failure = await SystemDocuments.CollectAsync(
            engine,
            Collection,
            new QueryRequest(Where: filter, Sort: [new SortSpec("created_at", SortDirection.Desc), new SortSpec("id")], Limit: PageSize, IncludeTotal: false),
            items,
            ToTransfer,
            maxRows: 2_000,
            cancellationToken);
        return failure is { } error ? error : items;
    }

    public async ValueTask<TransferWriteOutcome> InsertAsync(Dictionary<string, object?> values, CancellationToken cancellationToken)
    {
        values["version"] = 1L;
        var inserted = await engine.InsertDocumentAsync(SystemStore.SystemDb, Collection, SystemDocuments.BuildJson(values), cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ToTransfer(doc),
            UniqueConstraintFailure u => new TransferConflict("transfer_exists", u.Detail),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<TransferWriteOutcome> UpdateAsync(ProjectTransfer current, Dictionary<string, object?> patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        var fresh = await GetAsync(current.Id, cancellationToken);
        if (fresh is not ProjectTransfer latest)
        {
            return fresh switch
            {
                TransferNotFound nf => nf,
                SystemStorageError s => s,
                ProjectTransfer => new TransferConflict("transfer_changed", "The transfer changed. Try again."),
            };
        }

        if (latest.Version != current.Version)
        {
            return new TransferConflict("transfer_changed", "The transfer changed while this request ran. Reload it and try again.");
        }

        patch["version"] = current.Version + 1;
        var updated = await engine.UpdateDocumentAsync(SystemStore.SystemDb, Collection, current.Id, SystemDocuments.BuildJson(patch), partial: true, cancellationToken);
        return updated switch
        {
            StoredDocument doc => ToTransfer(doc),
            DocumentNotFound => new TransferNotFound("Transfer not found."),
            UniqueConstraintFailure u => new TransferConflict("transfer_exists", u.Detail),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public static TransactionOperation UpdateOperation(ProjectTransfer current, Dictionary<string, object?> patch)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(patch);
        patch["version"] = current.Version + 1;
        return new TransactionOperation(TransactionOpKind.Update, Collection, current.Id, SystemDocuments.BuildJson(patch));
    }

    public async ValueTask<string?> SnapshotAsync(string transferId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, transferId, cancellationToken: cancellationToken);
        return found is StoredDocument doc ? SystemDocuments.ReadString(doc, "snapshot_json") : null;
    }

    public DateTimeOffset Now => timeProvider.GetUtcNow();

    public static ProjectTransfer ToTransfer(StoredDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return new ProjectTransfer(
            doc.Id,
            SystemDocuments.ReadRequiredString(doc, "project_id"),
            SystemDocuments.ReadString(doc, "project_name") ?? string.Empty,
            SystemDocuments.ReadString(doc, "kind") ?? TransferKinds.User,
            SystemDocuments.ReadString(doc, "state") ?? TransferStates.Pending,
            SystemDocuments.ReadRequiredString(doc, "from_user"),
            SystemDocuments.ReadString(doc, "from_name") ?? string.Empty,
            SystemDocuments.ReadString(doc, "to_email") ?? string.Empty,
            SystemDocuments.ReadString(doc, "to_user"),
            SystemDocuments.ReadString(doc, "previous_owner_role") ?? PreviousOwnerRoles.Leave,
            SystemDocuments.ReadString(doc, "note"),
            ReadBool(doc, "personal"),
            SystemDocuments.ReadTimestamp(doc, "created_at") ?? doc.CreatedAt,
            SystemDocuments.ReadTimestamp(doc, "expires_at") ?? doc.CreatedAt,
            SystemDocuments.ReadTimestamp(doc, "accepted_at"),
            SystemDocuments.ReadTimestamp(doc, "switch_at"),
            SystemDocuments.ReadTimestamp(doc, "fence_start"),
            SystemDocuments.ReadTimestamp(doc, "switched_at"),
            SystemDocuments.ReadTimestamp(doc, "ended_at"),
            (int)SystemDocuments.ReadLong(doc, "hold_hours"),
            (int)SystemDocuments.ReadLong(doc, "reschedules"),
            SystemDocuments.ReadString(doc, "reschedule_reason"),
            SystemDocuments.ReadString(doc, "new_name"),
            SystemDocuments.ReadLong(doc, "version"),
            SystemDocuments.ReadString(doc, "admin_actor"),
            SystemDocuments.ReadString(doc, "admin_reason"),
            SystemDocuments.ReadString(doc, "admin_proof"),
            ReadBool(doc, "keep_plan_override"),
            SystemDocuments.ReadString(doc, "followups"))
        {
            Reminded = SystemDocuments.ReadString(doc, "reminded"),
            LaggingNodes = SystemDocuments.ReadString(doc, "lagging_nodes"),
            AcceptedCosts = SystemDocuments.ReadString(doc, "accepted_costs"),
            CaughtUpAt = SystemDocuments.ReadTimestamp(doc, "caught_up_at"),
        };
    }

    private static bool ReadBool(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.True;

    public static string Stamp(DateTimeOffset value) => SystemDocuments.Timestamp(value);

    public static string Hours(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static FilterNode OpenStates() =>
        new(FilterOperator.In, "state", JsonSerializer.SerializeToElement(new[] { TransferStates.Pending, TransferStates.Accepting, TransferStates.Scheduled }, ServerJson.Options));

    internal static FilterNode Eq(string field, string value) => new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));

    internal static FilterNode And(params FilterNode[] children) => new(FilterOperator.And, Children: children);
}
