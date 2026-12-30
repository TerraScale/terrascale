using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed class AppAlertRuleStore : IDisposable
{
    public const string Collection = "hosted_app_alert_rules";
    private const int ListPageSize = 500;

    private readonly DocumentEngine _engine;
    private readonly HostingDatabase _database;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, AppAlertRule> _cache = new(StringComparer.Ordinal);
    private readonly IDisposable _localSub;
    private readonly IDisposable _remoteSub;
    private readonly IDisposable _restoreSub;
    private readonly IDisposable _deleteSub;

    public AppAlertRuleStore(DocumentEngine engine, HostingDatabase database, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(time);
        _engine = engine;
        _database = database;
        _time = time;
        _localSub = engine.AddLocalCommitListener(OnBatch);
        _remoteSub = engine.AddRemoteApplyListener(OnBatch);
        _restoreSub = engine.AddDatabaseRestoredListener(OnRestored);
        _deleteSub = engine.AddDatabaseDeletedListener(OnDeleted);
    }

    public static CreateCollectionRequest Definitions(FieldDefinition project) =>
        new(
            Collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: HostingSchema.Apps, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("app_name", FieldType.Text, Required: true, MinLength: 1, MaxLength: 63),
                new FieldDefinition("enabled", FieldType.Bool, Required: true),
                new FieldDefinition("error_rate_limit", FieldType.Real, Required: true),
                new FieldDefinition("min_requests", FieldType.Whole, Required: true, Min: 1, Max: AppAlertRule.MaxMinRequests),
                new FieldDefinition("p95_ms_limit", FieldType.Real, Required: true),
                new FieldDefinition("sustained_minutes", FieldType.Whole, Required: true, Min: 1, Max: AppAlertRule.MaxMinutes),
                new FieldDefinition("recovery_minutes", FieldType.Whole, Required: true, Min: 1, Max: AppAlertRule.MaxMinutes),
                new FieldDefinition("dead_letter_enabled", FieldType.Bool, Required: true),
                new FieldDefinition("email_enabled", FieldType.Bool, Required: true),
                new FieldDefinition("webhook_enabled", FieldType.Bool, Required: true),
                new FieldDefinition("updated_at", FieldType.DateTime, Required: true),
                new FieldDefinition("updated_by", FieldType.Text, Required: true, MinLength: 1, MaxLength: 128),
            ],
            [
                new IndexDefinition("hosted_app_alert_rules_project", ["project_id"]),
                new IndexDefinition("hosted_app_alert_rules_app", ["app_id"], Unique: true),
            ]);

    public async ValueTask<AppAlertRuleLoadResult> GetAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_cache.TryGetValue(key.Id, out var cached))
        {
            return cached;
        }

        var outcome = await _engine.GetDocumentAsync(_database.DatabaseKey, Collection, key.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument doc => Cache(ReadRule(key, doc)),
            DocumentNotFound or CollectionNotFound => AppAlertRule.Default(key.ProjectId, key.Name),
            EngineValidationFailure v => new AppMetricsStorageFailure(v.Message),
            StorageFailure s => new AppMetricsStorageFailure(s.Detail),
        };
    }

    public async ValueTask<AppAlertRuleSaveResult> SaveAsync(
        AppKey key,
        PutAppAlertRuleRequest request,
        string updatedBy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        var now = _time.GetUtcNow();
        var actor = string.IsNullOrWhiteSpace(updatedBy) ? "unknown" : updatedBy.Length > 128 ? updatedBy[..128] : updatedBy;
        var payload = BuildPayload(key, request, now, actor);
        var outcome = await _engine.UpsertDocumentAsync(_database.DatabaseKey, Collection, key.Id, payload, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument => Cache(new AppAlertRule(
                key.ProjectId,
                key.Name,
                request.Enabled,
                request.ErrorRateLimit,
                request.MinRequests,
                request.P95DurationMsLimit,
                request.SustainedMinutes,
                request.RecoveryMinutes,
                request.DeadLetterEnabled,
                request.EmailEnabled,
                request.WebhookEnabled,
                Configured: true,
                UpdatedAt: now,
                UpdatedBy: actor)),
            CollectionNotFound => new AppMetricsStorageFailure("Alert rule storage is not initialized."),
            DocumentNotFound => new AppMetricsStorageFailure("Alert rule target was not found."),
            EngineValidationFailure v => new AppMetricsStorageFailure(v.Message),
            UniqueConstraintFailure u => new AppMetricsStorageFailure(u.Detail),
            ForeignKeyFailure fk => new AppMetricsStorageFailure(fk.Detail),
            StorageFailure s => new AppMetricsStorageFailure(s.Detail),
        };
    }

    public async ValueTask<IReadOnlyList<AppAlertRule>> ListEnabledAsync(CancellationToken cancellationToken)
    {
        var results = new List<AppAlertRule>();
        var after = string.Empty;
        while (true)
        {
            List<FilterNode> filters = [new FilterNode(FilterOperator.Eq, "enabled", JsonBool(true))];
            if (after.Length > 0)
            {
                filters.Add(new FilterNode(FilterOperator.Gt, "id", JsonString(after)));
            }

            var queried = await _engine.QueryAsync(
                _database.DatabaseKey,
                Collection,
                new QueryRequest(
                    Where: filters.Count == 1 ? filters[0] : new FilterNode(FilterOperator.And, Children: filters),
                    Sort: [new SortSpec("id")],
                    Limit: ListPageSize,
                    IncludeTotal: false),
                cancellationToken).ConfigureAwait(false);

            if (queried is not QueryResponse page || page.Items.Count == 0)
            {
                break;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                var doc = page.Items[i];
                var projectId = GetString(doc.Data, "project_id");
                var appName = GetString(doc.Data, "app_name");
                if (!string.IsNullOrEmpty(projectId) && !string.IsNullOrEmpty(appName))
                {
                    var rule = ReadRule(new AppKey(projectId, appName), doc);
                    Cache(rule);
                    results.Add(rule);
                }
            }

            if (page.Items.Count < ListPageSize)
            {
                break;
            }

            after = page.Items[^1].Id;
        }

        return results;
    }

    public void Dispose()
    {
        _localSub.Dispose();
        _remoteSub.Dispose();
        _restoreSub.Dispose();
        _deleteSub.Dispose();
    }

    private AppAlertRule Cache(AppAlertRule rule)
    {
        var key = new AppKey(rule.ProjectId, rule.App);
        _cache[key.Id] = rule;
        return rule;
    }

    private void OnBatch(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (string.Equals(entry.Collection, Collection, StringComparison.Ordinal)
                || string.Equals(entry.Collection, HostingSchema.Apps, StringComparison.Ordinal))
            {
                if (entry.DocId is { Length: > 0 } id)
                {
                    _cache.TryRemove(id, out _);
                }
                else
                {
                    _cache.Clear();
                    return;
                }
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            _cache.Clear();
        }
    }

    private void OnDeleted(DatabaseDeletedEvent deleted)
    {
        if (string.Equals(deleted.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            _cache.Clear();
        }
    }

    private static AppAlertRule ReadRule(AppKey key, StoredDocument doc)
    {
        var updatedAt = GetString(doc.Data, "updated_at") is { } raw
            && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : (DateTimeOffset?)null;
        return new AppAlertRule(
            key.ProjectId,
            key.Name,
            GetBool(doc.Data, "enabled", fallback: false),
            GetDouble(doc.Data, "error_rate_limit", AppAlertRule.DefaultErrorRateLimit),
            GetLong(doc.Data, "min_requests", AppAlertRule.DefaultMinRequests),
            GetDouble(doc.Data, "p95_ms_limit", AppAlertRule.DefaultP95DurationMsLimit),
            (int)Math.Clamp(GetLong(doc.Data, "sustained_minutes", AppAlertRule.DefaultSustainedMinutes), 1, AppAlertRule.MaxMinutes),
            (int)Math.Clamp(GetLong(doc.Data, "recovery_minutes", AppAlertRule.DefaultRecoveryMinutes), 1, AppAlertRule.MaxMinutes),
            GetBool(doc.Data, "dead_letter_enabled", fallback: false),
            GetBool(doc.Data, "email_enabled", fallback: true),
            GetBool(doc.Data, "webhook_enabled", fallback: true),
            Configured: true,
            UpdatedAt: updatedAt,
            UpdatedBy: GetString(doc.Data, "updated_by"));
    }

    private static JsonElement BuildPayload(AppKey key, PutAppAlertRuleRequest request, DateTimeOffset now, string updatedBy)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("project_id", key.ProjectId);
            writer.WriteString("app_id", key.Id);
            writer.WriteString("app_name", key.Name);
            writer.WriteBoolean("enabled", request.Enabled);
            writer.WriteNumber("error_rate_limit", request.ErrorRateLimit);
            writer.WriteNumber("min_requests", request.MinRequests);
            writer.WriteNumber("p95_ms_limit", request.P95DurationMsLimit);
            writer.WriteNumber("sustained_minutes", request.SustainedMinutes);
            writer.WriteNumber("recovery_minutes", request.RecoveryMinutes);
            writer.WriteBoolean("dead_letter_enabled", request.DeadLetterEnabled);
            writer.WriteBoolean("email_enabled", request.EmailEnabled);
            writer.WriteBoolean("webhook_enabled", request.WebhookEnabled);
            writer.WriteString("updated_at", now.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("updated_by", updatedBy);
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static string? GetString(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool GetBool(IReadOnlyDictionary<string, JsonElement> data, string field, bool fallback) =>
        data.TryGetValue(field, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;

    private static long GetLong(IReadOnlyDictionary<string, JsonElement> data, string field, long fallback) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value)
            ? value
            : fallback;

    private static double GetDouble(IReadOnlyDictionary<string, JsonElement> data, string field, double fallback) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var value)
            ? value
            : fallback;

    private static JsonElement JsonBool(bool value)
    {
        using var doc = JsonDocument.Parse(value ? "true" : "false");
        return doc.RootElement.Clone();
    }

    private static JsonElement JsonString(string value)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStringValue(value);
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }
}
