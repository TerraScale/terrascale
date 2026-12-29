using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Metrics;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed class AppErrorAlertRuleStore : IDisposable
{
    public const string Collection = "hosted_app_error_alert_rules";
    private const int PageSize = 500;

    private readonly DocumentEngine _engine;
    private readonly HostingDatabase _database;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, AppErrorAlertRule> _cache = new(StringComparer.Ordinal);
    private readonly IDisposable _localSub;
    private readonly IDisposable _remoteSub;
    private readonly IDisposable _restoreSub;
    private readonly IDisposable _deleteSub;

    public AppErrorAlertRuleStore(DocumentEngine engine, HostingDatabase database, TimeProvider time)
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
                new FieldDefinition("new_issue_enabled", FieldType.Bool, Required: true),
                new FieldDefinition("regression_enabled", FieldType.Bool, Required: true),
                new FieldDefinition("spike_enabled", FieldType.Bool, Required: true),
                new FieldDefinition("spike_threshold", FieldType.Whole, Required: true, Min: 1, Max: AppErrorAlertRule.MaxSpikeThreshold),
                new FieldDefinition("spike_window_minutes", FieldType.Whole, Required: true, Min: 1, Max: AppErrorAlertRule.MaxSpikeWindowMinutes),
                new FieldDefinition("spike_multiplier", FieldType.Real, Required: true),
                new FieldDefinition("spike_cooldown_minutes", FieldType.Whole, Required: true, Min: 1, Max: AppErrorAlertRule.MaxSpikeCooldownMinutes),
                new FieldDefinition("email_enabled", FieldType.Bool, Required: true),
                new FieldDefinition("webhook_enabled", FieldType.Bool, Required: true),
                new FieldDefinition("updated_at", FieldType.DateTime, Required: true),
                new FieldDefinition("updated_by", FieldType.Text, Required: true, MinLength: 1, MaxLength: 128),
            ],
            [
                new IndexDefinition("hosted_app_error_alert_rules_project", ["project_id"]),
                new IndexDefinition("hosted_app_error_alert_rules_app", ["app_id"], Unique: true),
            ]);

    public async ValueTask<AppErrorAlertRuleOutcome> GetAsync(AppKey key, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(key.Id, out var cached))
        {
            return cached;
        }

        var outcome = await _engine.GetDocumentAsync(_database.DatabaseKey, Collection, key.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument doc => Cache(ReadRule(key, doc)),
            DocumentNotFound or CollectionNotFound => AppErrorAlertRule.Default(key.ProjectId, key.Name),
            EngineValidationFailure v => new AppErrorStorageFailure(v.Message),
            StorageFailure s => new AppErrorStorageFailure(s.Detail),
        };
    }

    public async ValueTask<AppErrorAlertRuleOutcome> SaveAsync(
        AppKey key,
        PutAppErrorAlertRuleRequest request,
        string updatedBy,
        CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var actor = string.IsNullOrWhiteSpace(updatedBy) ? "unknown" : ErrorScrubber.SanitizeLine(updatedBy.Trim(), 128);
        var payload = BuildPayload(key, request, now, actor);
        var outcome = await _engine.UpsertDocumentAsync(_database.DatabaseKey, Collection, key.Id, payload, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument => Cache(new AppErrorAlertRule(
                key.ProjectId,
                key.Name,
                request.Enabled,
                request.NewIssueEnabled,
                request.RegressionEnabled,
                request.SpikeEnabled,
                request.SpikeThreshold,
                request.SpikeWindowMinutes,
                request.SpikeMultiplier,
                request.SpikeCooldownMinutes,
                request.EmailEnabled,
                request.WebhookEnabled,
                Configured: true,
                UpdatedAt: now,
                UpdatedBy: actor)),
            CollectionNotFound => new AppErrorStorageFailure("Error alert rule storage is not initialized."),
            DocumentNotFound => new AppErrorStorageFailure("Error alert rule target was not found."),
            EngineValidationFailure v => new AppErrorStorageFailure(v.Message),
            UniqueConstraintFailure u => new AppErrorStorageFailure(u.Detail),
            ForeignKeyFailure fk => new AppErrorStorageFailure(fk.Detail),
            StorageFailure s => new AppErrorStorageFailure(s.Detail),
        };
    }

    public async ValueTask<IReadOnlyList<AppErrorAlertRule>> ListEnabledAsync(CancellationToken cancellationToken)
    {
        var results = new List<AppErrorAlertRule>();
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
                    Limit: PageSize,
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

            if (page.Items.Count < PageSize)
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

    private AppErrorAlertRule Cache(AppErrorAlertRule rule)
    {
        _cache[new AppKey(rule.ProjectId, rule.App).Id] = rule;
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

    private static AppErrorAlertRule ReadRule(AppKey key, StoredDocument doc)
    {
        var updatedAt = GetString(doc.Data, "updated_at") is { } raw
            && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : (DateTimeOffset?)null;
        return new AppErrorAlertRule(
            key.ProjectId,
            key.Name,
            GetBool(doc.Data, "enabled", false),
            GetBool(doc.Data, "new_issue_enabled", true),
            GetBool(doc.Data, "regression_enabled", true),
            GetBool(doc.Data, "spike_enabled", true),
            Math.Clamp(GetLong(doc.Data, "spike_threshold", AppErrorAlertRule.DefaultSpikeThreshold), 1, AppErrorAlertRule.MaxSpikeThreshold),
            (int)Math.Clamp(GetLong(doc.Data, "spike_window_minutes", AppErrorAlertRule.DefaultSpikeWindowMinutes), 1, AppErrorAlertRule.MaxSpikeWindowMinutes),
            Math.Clamp(GetDouble(doc.Data, "spike_multiplier", AppErrorAlertRule.DefaultSpikeMultiplier), 1.0, AppErrorAlertRule.MaxSpikeMultiplier),
            (int)Math.Clamp(GetLong(doc.Data, "spike_cooldown_minutes", AppErrorAlertRule.DefaultSpikeCooldownMinutes), 1, AppErrorAlertRule.MaxSpikeCooldownMinutes),
            GetBool(doc.Data, "email_enabled", true),
            GetBool(doc.Data, "webhook_enabled", true),
            Configured: true,
            UpdatedAt: updatedAt,
            UpdatedBy: GetString(doc.Data, "updated_by"));
    }

    private static JsonElement BuildPayload(AppKey key, PutAppErrorAlertRuleRequest req, DateTimeOffset now, string updatedBy)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("project_id", key.ProjectId);
            w.WriteString("app_id", key.Id);
            w.WriteString("app_name", key.Name);
            w.WriteBoolean("enabled", req.Enabled);
            w.WriteBoolean("new_issue_enabled", req.NewIssueEnabled);
            w.WriteBoolean("regression_enabled", req.RegressionEnabled);
            w.WriteBoolean("spike_enabled", req.SpikeEnabled);
            w.WriteNumber("spike_threshold", req.SpikeThreshold);
            w.WriteNumber("spike_window_minutes", req.SpikeWindowMinutes);
            w.WriteNumber("spike_multiplier", req.SpikeMultiplier);
            w.WriteNumber("spike_cooldown_minutes", req.SpikeCooldownMinutes);
            w.WriteBoolean("email_enabled", req.EmailEnabled);
            w.WriteBoolean("webhook_enabled", req.WebhookEnabled);
            w.WriteString("updated_at", now.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("updated_by", updatedBy);
            w.WriteEndObject();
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

internal sealed class AppErrorAlertStateStore(
    DocumentEngine engine,
    HostingDatabase database,
    TimeProvider time)
{
    public const string Collection = "hosted_app_error_alert_states";

    public static CreateCollectionRequest Definitions(FieldDefinition project) =>
        new(
            Collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("app_id", FieldType.Ref, Required: true, RefCollection: HostingSchema.Apps, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("status", FieldType.Text, Required: true, AllowedValues: ["normal", "firing"]),
                new FieldDefinition("episode", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("last_fired_at", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("cooldown_until", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("last_value", FieldType.Real, Required: true),
                new FieldDefinition("last_limit", FieldType.Real, Required: true),
                new FieldDefinition("updated_at", FieldType.Whole, Required: true),
            ],
            [
                new IndexDefinition("hosted_app_error_alert_states_project", ["project_id"]),
                new IndexDefinition("hosted_app_error_alert_states_app", ["app_id"]),
            ]);

    public async ValueTask<AppErrorSpikeState> LoadAsync(AppKey key, CancellationToken cancellationToken)
    {
        var nowEpoch = time.GetUtcNow().ToUnixTimeSeconds();
        var outcome = await engine.GetDocumentAsync(database.DatabaseKey, Collection, ErrorIds.SpikeStateDocId(key), cancellationToken: cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument doc => new AppErrorSpikeState(
                key.ProjectId,
                key.Name,
                GetString(doc.Data, "status") ?? "normal",
                GetLong(doc.Data, "episode", 0),
                GetLong(doc.Data, "last_fired_at", 0),
                GetLong(doc.Data, "cooldown_until", 0),
                GetDouble(doc.Data, "last_value", 0),
                GetDouble(doc.Data, "last_limit", 0),
                GetLong(doc.Data, "updated_at", nowEpoch)),
            DocumentNotFound or CollectionNotFound or EngineValidationFailure or StorageFailure =>
                AppErrorSpikeState.Initial(key.ProjectId, key.Name, nowEpoch),
        };
    }

    public async ValueTask<AppErrorStorageFailure?> SaveAsync(AppErrorSpikeState state, CancellationToken cancellationToken)
    {
        var key = new AppKey(state.ProjectId, state.App);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("project_id", key.ProjectId);
            w.WriteString("app_id", key.Id);
            w.WriteString("status", state.Status);
            w.WriteNumber("episode", Math.Max(0, state.Episode));
            w.WriteNumber("last_fired_at", Math.Max(0, state.LastFiredEpoch));
            w.WriteNumber("cooldown_until", Math.Max(0, state.CooldownUntilEpoch));
            w.WriteNumber("last_value", state.LastValue);
            w.WriteNumber("last_limit", state.LastLimit);
            w.WriteNumber("updated_at", state.UpdatedAtEpoch);
            w.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        var outcome = await engine.UpsertDocumentAsync(database.DatabaseKey, Collection, ErrorIds.SpikeStateDocId(key), doc.RootElement.Clone(), cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument => null,
            CollectionNotFound => new AppErrorStorageFailure("Error alert state storage is not initialized."),
            DocumentNotFound => new AppErrorStorageFailure("Error alert state target was not found."),
            EngineValidationFailure v => new AppErrorStorageFailure(v.Message),
            UniqueConstraintFailure u => new AppErrorStorageFailure(u.Detail),
            ForeignKeyFailure fk => new AppErrorStorageFailure(fk.Detail),
            StorageFailure s => new AppErrorStorageFailure(s.Detail),
        };
    }

    private static string? GetString(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long GetLong(IReadOnlyDictionary<string, JsonElement> data, string field, long fallback) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value)
            ? value
            : fallback;

    private static double GetDouble(IReadOnlyDictionary<string, JsonElement> data, string field, double fallback) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var value)
            ? value
            : fallback;
}

internal sealed class AppErrorAlertEvaluator(
    AppErrorIssueStore issueStore,
    AppErrorAlertStateStore stateStore,
    IAppAlertSink alertSink,
    TimeProvider timeProvider)
{
    public async ValueTask<IReadOnlyList<AppAlertEvent>> EvaluateAsync(
        AppKey key,
        AppErrorAlertRule rule,
        long recentSpikeErrors,
        long baselineErrors,
        long baselineHours,
        CancellationToken cancellationToken)
    {
        if (!rule.Enabled)
        {
            return [];
        }

        var now = timeProvider.GetUtcNow();
        var nowEpoch = now.ToUnixTimeSeconds();
        var emitted = new List<AppAlertEvent>();

        if (rule.NewIssueEnabled || rule.RegressionEnabled)
        {
            var issues = await issueStore.ListByAppAsync(key, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < issues.Count; i++)
            {
                var issue = issues[i];
                if (issue.Status == ErrorIssueStatuses.Ignored)
                {
                    continue;
                }

                if (rule.NewIssueEnabled && !issue.AlertNewNotified && issue.Status == ErrorIssueStatuses.Open)
                {
                    var marked = await issueStore.MarkAlertNotifiedAsync(key, issue, newIssueNotified: true, issue.AlertRegressionNotified, cancellationToken).ConfigureAwait(false);
                    if (marked is AppErrorIssueRecord)
                    {
                        var episode = StableEpisode(issue.Fingerprint, 1);
                        var ev = new AppAlertEvent(
                            key.ProjectId,
                            key.Name,
                            ErrorAlertKinds.NewIssue,
                            AppAlertTransition.Started,
                            episode,
                            1,
                            1,
                            1,
                            now,
                            $"New error issue in '{key.Name}' ({issue.FirstRelease}): {issue.Title} [{issue.Fingerprint[..8]}]",
                            rule.EmailEnabled,
                            rule.WebhookEnabled);
                        emitted.Add(ev);
                        issue = issue with { AlertNewNotified = true };
                    }
                }

                if (rule.RegressionEnabled && issue.RegressionCount > issue.AlertRegressionNotified)
                {
                    var marked = await issueStore.MarkAlertNotifiedAsync(key, issue, issue.AlertNewNotified, issue.RegressionCount, cancellationToken).ConfigureAwait(false);
                    if (marked is AppErrorIssueRecord)
                    {
                        var episode = StableEpisode(issue.Fingerprint, issue.RegressionCount + 1);
                        var rel = issue.LastRegressedInRelease ?? issue.LastRelease;
                        var ev = new AppAlertEvent(
                            key.ProjectId,
                            key.Name,
                            ErrorAlertKinds.Regression,
                            AppAlertTransition.Started,
                            episode,
                            issue.RegressionCount,
                            1,
                            1,
                            now,
                            $"Error regression in '{key.Name}' release '{rel}': {issue.Title} [{issue.Fingerprint[..8]}]",
                            rule.EmailEnabled,
                            rule.WebhookEnabled);
                        emitted.Add(ev);
                    }
                }
            }
        }

        if (rule.SpikeEnabled)
        {
            var windowsPerHour = 60.0 / Math.Max(1, rule.SpikeWindowMinutes);
            var baselinePerWindow = baselineHours > 0 ? (double)baselineErrors / (baselineHours * windowsPerHour) : 0.0;
            var dynamicLimit = Math.Max((double)rule.SpikeThreshold, baselinePerWindow * rule.SpikeMultiplier);
            var breached = recentSpikeErrors >= dynamicLimit;
            var state = await stateStore.LoadAsync(key, cancellationToken).ConfigureAwait(false);
            var cooldownSeconds = Math.Max(1, rule.SpikeCooldownMinutes) * 60L;

            if (state.Status == "normal")
            {
                if (breached && nowEpoch >= state.CooldownUntilEpoch)
                {
                    var episode = state.Episode + 1;
                    var next = state with
                    {
                        Status = "firing",
                        Episode = episode,
                        LastFiredEpoch = nowEpoch,
                        CooldownUntilEpoch = nowEpoch + cooldownSeconds,
                        LastValue = recentSpikeErrors,
                        LastLimit = dynamicLimit,
                        UpdatedAtEpoch = nowEpoch,
                    };
                    if (await stateStore.SaveAsync(next, cancellationToken).ConfigureAwait(false) is null)
                    {
                        emitted.Add(new AppAlertEvent(
                            key.ProjectId,
                            key.Name,
                            ErrorAlertKinds.Spike,
                            AppAlertTransition.Started,
                            episode,
                            recentSpikeErrors,
                            dynamicLimit,
                            rule.SpikeWindowMinutes,
                            now,
                            $"Error spike in '{key.Name}': {recentSpikeErrors} errors in {rule.SpikeWindowMinutes}m (limit {dynamicLimit:0.#}).",
                            rule.EmailEnabled,
                            rule.WebhookEnabled));
                    }
                }
            }
            else if (!breached)
            {
                var next = state with
                {
                    Status = "normal",
                    LastValue = recentSpikeErrors,
                    LastLimit = dynamicLimit,
                    UpdatedAtEpoch = nowEpoch,
                };
                await stateStore.SaveAsync(next, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var next = state with
                {
                    LastValue = recentSpikeErrors,
                    LastLimit = dynamicLimit,
                    UpdatedAtEpoch = nowEpoch,
                };
                if (next != state)
                {
                    await stateStore.SaveAsync(next, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        for (var i = 0; i < emitted.Count; i++)
        {
            await alertSink.NotifyAsync(emitted[i], cancellationToken).ConfigureAwait(false);
        }

        return emitted;
    }

    private static long StableEpisode(string fingerprint, int ordinal)
    {
        var hash = ErrorDistinctSketch.Hash64(fingerprint);
        var positive = (long)(hash & 0x0000_FFFF_FFFF_FFFFUL);
        return (positive << 8) | (uint)(ordinal & 0xFF);
    }
}
