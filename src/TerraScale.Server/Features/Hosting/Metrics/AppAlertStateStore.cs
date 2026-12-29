using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed class AppAlertStateStore : IAppAlertStateStore
{
    public const string Collection = "hosted_app_alert_states";

    private readonly DocumentEngine _engine;
    private readonly HostingDatabase _database;
    private readonly TimeProvider _time;

    public AppAlertStateStore(DocumentEngine engine, HostingDatabase database, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(time);
        _engine = engine;
        _database = database;
        _time = time;
    }

    private static readonly string[] AllKinds =
    [
        AppAlertKinds.ErrorRate,
        AppAlertKinds.P95Duration,
        AppAlertKinds.DeadLetter,
    ];

    public static CreateCollectionRequest Definitions(FieldDefinition project) =>
        new(
            Collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: HostingSchema.Apps, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("kind", FieldType.Text, Required: true, AllowedValues: [AppAlertKinds.ErrorRate, AppAlertKinds.P95Duration, AppAlertKinds.DeadLetter]),
                new FieldDefinition("status", FieldType.Text, Required: true, AllowedValues: [AppAlertStatuses.Normal, AppAlertStatuses.Pending, AppAlertStatuses.Firing]),
                new FieldDefinition("episode", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("breached_since", FieldType.Whole),
                new FieldDefinition("healthy_since", FieldType.Whole),
                new FieldDefinition("last_seen_dead_letters", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("last_value", FieldType.Real, Required: true),
                new FieldDefinition("last_limit", FieldType.Real, Required: true),
                new FieldDefinition("updated_at", FieldType.Whole, Required: true),
                new FieldDefinition("last_started_at", FieldType.Whole),
                new FieldDefinition("last_recovered_at", FieldType.Whole),
                new FieldDefinition("triggered_value", FieldType.Real),
            ],
            [
                new IndexDefinition("hosted_app_alert_states_project", ["project_id"]),
                new IndexDefinition("hosted_app_alert_states_app", ["app_id"]),
            ]);

    public static string StateId(AppKey key, string kind) => $"{key.Id}_{kind}";

    public async ValueTask<IReadOnlyList<AppAlertKindState>> ReadKindStatesAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var nowEpoch = _time.GetUtcNow().ToUnixTimeSeconds();
        var states = new AppAlertKindState[AllKinds.Length];
        for (var i = 0; i < AllKinds.Length; i++)
        {
            var kind = AllKinds[i];
            var outcome = await _engine.GetDocumentAsync(_database.DatabaseKey, Collection, StateId(key, kind), cancellationToken: cancellationToken).ConfigureAwait(false);
            states[i] = outcome switch
            {
                StoredDocument doc => ReadState(key, kind, doc, nowEpoch).ToKindState(),
                DocumentNotFound or CollectionNotFound or EngineValidationFailure or StorageFailure =>
                    new AppAlertKindState(kind, AppAlertPublicStates.Unknown, null, null, null, null, null, null, null),
            };
        }

        return states;
    }

    public async ValueTask<AppAlertState> LoadAsync(AppKey key, string kind, CancellationToken cancellationToken)
    {
        var nowEpoch = _time.GetUtcNow().ToUnixTimeSeconds();
        var outcome = await _engine.GetDocumentAsync(_database.DatabaseKey, Collection, StateId(key, kind), cancellationToken: cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument doc => ReadState(key, kind, doc, nowEpoch),
            DocumentNotFound or CollectionNotFound or EngineValidationFailure or StorageFailure =>
                AppAlertState.Initial(key.ProjectId, key.Name, kind, nowEpoch),
        };
    }

    private static AppAlertState ReadState(AppKey key, string kind, StoredDocument doc, long nowEpoch) =>
        new(
            key.ProjectId,
            key.Name,
            kind,
            GetString(doc.Data, "status") ?? AppAlertStatuses.Normal,
            GetLong(doc.Data, "episode", 0),
            GetNullableLong(doc.Data, "breached_since"),
            GetNullableLong(doc.Data, "healthy_since"),
            GetLong(doc.Data, "last_seen_dead_letters", 0),
            GetDouble(doc.Data, "last_value", 0),
            GetDouble(doc.Data, "last_limit", 0),
            GetLong(doc.Data, "updated_at", nowEpoch),
            GetNullableLong(doc.Data, "last_started_at"),
            GetNullableLong(doc.Data, "last_recovered_at"),
            GetNullableDouble(doc.Data, "triggered_value"));

    public async ValueTask<AppMetricsStorageFailure?> SaveAsync(AppAlertState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        var key = new AppKey(state.ProjectId, state.App);
        var payload = BuildPayload(key, state);
        var outcome = await _engine.UpsertDocumentAsync(_database.DatabaseKey, Collection, StateId(key, state.Kind), payload, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument => null,
            CollectionNotFound => new AppMetricsStorageFailure("Alert state storage is not initialized."),
            DocumentNotFound => new AppMetricsStorageFailure("Alert state target was not found."),
            EngineValidationFailure v => new AppMetricsStorageFailure(v.Message),
            UniqueConstraintFailure u => new AppMetricsStorageFailure(u.Detail),
            ForeignKeyFailure fk => new AppMetricsStorageFailure(fk.Detail),
            StorageFailure s => new AppMetricsStorageFailure(s.Detail),
        };
    }

    private static JsonElement BuildPayload(AppKey key, AppAlertState state)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("project_id", key.ProjectId);
            writer.WriteString("app_id", key.Id);
            writer.WriteString("kind", state.Kind);
            writer.WriteString("status", state.Status);
            writer.WriteNumber("episode", Math.Max(0, state.Episode));
            if (state.BreachedSinceEpoch is { } breached)
            {
                writer.WriteNumber("breached_since", breached);
            }
            else
            {
                writer.WriteNull("breached_since");
            }

            if (state.HealthySinceEpoch is { } healthy)
            {
                writer.WriteNumber("healthy_since", healthy);
            }
            else
            {
                writer.WriteNull("healthy_since");
            }

            writer.WriteNumber("last_seen_dead_letters", Math.Max(0, state.LastSeenDeadLetters));
            writer.WriteNumber("last_value", state.LastValue);
            writer.WriteNumber("last_limit", state.LastLimit);
            writer.WriteNumber("updated_at", state.UpdatedAtEpoch);
            if (state.LastStartedAtEpoch is { } lastStarted)
            {
                writer.WriteNumber("last_started_at", lastStarted);
            }
            else
            {
                writer.WriteNull("last_started_at");
            }

            if (state.LastRecoveredAtEpoch is { } lastRecovered)
            {
                writer.WriteNumber("last_recovered_at", lastRecovered);
            }
            else
            {
                writer.WriteNull("last_recovered_at");
            }

            if (state.TriggeredValue is { } triggered)
            {
                writer.WriteNumber("triggered_value", triggered);
            }
            else
            {
                writer.WriteNull("triggered_value");
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static string? GetString(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long GetLong(IReadOnlyDictionary<string, JsonElement> data, string field, long fallback) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value)
            ? value
            : fallback;

    private static long? GetNullableLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value)
            ? value
            : null;

    private static double GetDouble(IReadOnlyDictionary<string, JsonElement> data, string field, double fallback) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var value)
            ? value
            : fallback;

    private static double? GetNullableDouble(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var value)
            ? value
            : null;
}
