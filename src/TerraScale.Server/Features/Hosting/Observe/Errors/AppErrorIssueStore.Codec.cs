using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed partial class AppErrorIssueStore
{
    private void OnBatch(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            var isDelete = string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);

            if (string.Equals(entry.Collection, "projects", StringComparison.Ordinal) && isDelete && entry.DocId is { Length: > 0 } projectId)
            {
                _cache.Clear();
                _pendingCleanups.Enqueue(new LocalCleanupWork(CleanupKind.Project, projectId, null, null));
                continue;
            }

            if (string.Equals(entry.Collection, HostingSchema.Apps, StringComparison.Ordinal) && isDelete && entry.DocId is { Length: > 0 } appId)
            {
                _cache.Clear();
                _pendingCleanups.Enqueue(new LocalCleanupWork(CleanupKind.App, appId, null, null));
                continue;
            }

            if (string.Equals(entry.Collection, Collection, StringComparison.Ordinal))
            {
                if (entry.DocId is { Length: > 0 } docId)
                {
                    if (_cache.TryRemove(docId, out var removed) && isDelete)
                    {
                        _pendingCleanups.Enqueue(new LocalCleanupWork(
                            CleanupKind.Issue,
                            docId,
                            new AppKey(removed.ProjectId, removed.App),
                            removed.Fingerprint));
                    }
                }
                else
                {
                    _cache.Clear();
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

    private void OnDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        if (string.Equals(deleted.DatabaseKey, _database.DatabaseKey, StringComparison.Ordinal))
        {
            _cache.Clear();
        }
    }

    private static bool TryParseAppId(string appId, out AppKey key)
    {
        var sep = appId.LastIndexOf('_');
        if (sep > 0 && sep + 1 < appId.Length)
        {
            key = new AppKey(appId[..sep], appId[(sep + 1)..]);
            return true;
        }

        key = default!;
        return false;
    }

    private static List<string> MergeReleases(IReadOnlyList<string> existing, IReadOnlyList<string> incoming, string latest)
    {
        var list = new List<string>(Math.Min(existing.Count + incoming.Count + 1, MaxReleasesPerIssue));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string rel)
        {
            if (!string.IsNullOrWhiteSpace(rel) && list.Count < MaxReleasesPerIssue && seen.Add(rel))
            {
                list.Add(rel);
            }
        }

        for (var i = 0; i < existing.Count; i++)
        {
            Add(existing[i]);
        }

        for (var i = 0; i < incoming.Count; i++)
        {
            Add(incoming[i]);
        }

        Add(latest);
        return list;
    }

    private static string SanitizeActor(string? actor) =>
        string.IsNullOrWhiteSpace(actor) ? "unknown" : ErrorScrubber.SanitizeLine(actor.Trim(), 128);

    private AppErrorIssueRecord ReadRecord(StoredDocument doc)
    {
        var data = doc.Data;
        var ignoreUntil = GetDateTime(data, "ignore_until");
        var ignoreCount = GetNullableLong(data, "ignore_until_count");
        var ignoreNextRel = GetBool(data, "ignore_until_next_release", false);
        var ignoreRule = ignoreUntil is not null || ignoreCount is not null || ignoreNextRel
            ? new ErrorIgnoreRule(ignoreUntil, ignoreCount, ignoreNextRel)
            : null;

        var releases = data.TryGetValue("releases", out var relEl) && relEl.ValueKind == JsonValueKind.Array
            ? JsonSerializer.Deserialize<List<string>>(relEl.GetRawText(), ServerJson.Options) ?? []
            : [];

        var notes = data.TryGetValue("notes", out var notesEl) && notesEl.ValueKind == JsonValueKind.Array
            ? JsonSerializer.Deserialize<List<AppErrorIssueNote>>(notesEl.GetRawText(), ServerJson.Options) ?? []
            : [];

        var nowFallback = doc.UpdatedAt == default ? _time.GetUtcNow() : doc.UpdatedAt;
        return new AppErrorIssueRecord(
            ProjectId: GetString(data, "project_id") ?? string.Empty,
            App: GetString(data, "app_name") ?? string.Empty,
            Fingerprint: GetString(data, "fingerprint") ?? string.Empty,
            Status: GetString(data, "status") ?? ErrorIssueStatuses.Open,
            Type: GetString(data, "type") ?? "Error",
            Title: GetString(data, "title") ?? "Unhandled error",
            Culprit: GetString(data, "culprit") ?? "unknown",
            Level: GetString(data, "level") ?? "error",
            Source: GetString(data, "source") ?? "auto",
            Assignee: GetString(data, "assignee"),
            FirstSeen: GetDateTime(data, "first_seen") ?? nowFallback,
            LastSeen: GetDateTime(data, "last_seen") ?? nowFallback,
            FirstRelease: GetString(data, "first_release") ?? "unknown",
            LastRelease: GetString(data, "last_release") ?? "unknown",
            Releases: releases,
            ResolvedInRelease: GetString(data, "resolved_in_release"),
            ResolvedAt: GetDateTime(data, "resolved_at"),
            ResolvedReleaseCreatedAt: GetDateTime(data, "resolved_release_created_at"),
            RegressionCount: (int)Math.Max(0, GetLong(data, "regression_count", 0)),
            LastRegressedAt: GetDateTime(data, "last_regressed_at"),
            LastRegressedInRelease: GetString(data, "last_regressed_in_release"),
            IgnoreRule: ignoreRule,
            IgnoreBaseCount: GetNullableLong(data, "ignore_base_count"),
            Notes: notes,
            AlertNewNotified: GetBool(data, "alert_new_notified", false),
            AlertRegressionNotified: (int)Math.Max(0, GetLong(data, "alert_regression_notified", 0)),
            UpdatedAt: GetDateTime(data, "updated_at") ?? nowFallback,
            UpdatedBy: GetString(data, "updated_by") ?? "system",
            SymbolFingerprint: GetString(data, "symbol_fingerprint"));
    }

    private static JsonElement BuildPayload(AppKey key, AppErrorIssueRecord r)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("project_id", key.ProjectId);
            w.WriteString("app_id", key.Id);
            w.WriteString("app_name", key.Name);
            w.WriteString("fingerprint", r.Fingerprint);
            w.WriteString("status", r.Status);
            w.WriteString("type", r.Type);
            w.WriteString("title", r.Title);
            w.WriteString("culprit", r.Culprit);
            w.WriteString("level", r.Level);
            w.WriteString("source", r.Source);
            WriteNullableString(w, "assignee", r.Assignee);
            w.WriteString("first_seen", r.FirstSeen.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("last_seen", r.LastSeen.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("first_release", r.FirstRelease);
            w.WriteString("last_release", r.LastRelease);
            w.WritePropertyName("releases");
            JsonSerializer.Serialize(w, r.Releases, ServerJson.Options);
            WriteNullableString(w, "resolved_in_release", r.ResolvedInRelease);
            WriteNullableDateTime(w, "resolved_at", r.ResolvedAt);
            WriteNullableDateTime(w, "resolved_release_created_at", r.ResolvedReleaseCreatedAt);
            w.WriteNumber("regression_count", Math.Max(0, r.RegressionCount));
            WriteNullableDateTime(w, "last_regressed_at", r.LastRegressedAt);
            WriteNullableString(w, "last_regressed_in_release", r.LastRegressedInRelease);
            WriteNullableDateTime(w, "ignore_until", r.IgnoreRule?.UntilTime);
            WriteNullableLong(w, "ignore_until_count", r.IgnoreRule?.UntilCount);
            WriteNullableLong(w, "ignore_base_count", r.IgnoreBaseCount);
            w.WriteBoolean("ignore_until_next_release", r.IgnoreRule?.UntilNextRelease ?? false);
            w.WritePropertyName("notes");
            JsonSerializer.Serialize(w, r.Notes, ServerJson.Options);
            w.WriteBoolean("alert_new_notified", r.AlertNewNotified);
            w.WriteNumber("alert_regression_notified", Math.Max(0, r.AlertRegressionNotified));
            w.WriteString("updated_at", r.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("updated_by", r.UpdatedBy);
            WriteNullableString(w, "symbol_fingerprint", r.SymbolFingerprint);
            w.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static void WriteNullableString(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null)
        {
            w.WriteNull(name);
        }
        else
        {
            w.WriteString(name, value);
        }
    }

    private static void WriteNullableDateTime(Utf8JsonWriter w, string name, DateTimeOffset? value)
    {
        if (value is { } dt)
        {
            w.WriteString(name, dt.ToString("O", CultureInfo.InvariantCulture));
        }
        else
        {
            w.WriteNull(name);
        }
    }

    private static void WriteNullableLong(Utf8JsonWriter w, string name, long? value)
    {
        if (value is { } v)
        {
            w.WriteNumber(name, v);
        }
        else
        {
            w.WriteNull(name);
        }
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

    private static long? GetNullableLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value)
            ? value
            : null;

    private static DateTimeOffset? GetDateTime(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        GetString(data, field) is { } raw
        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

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

    private enum CleanupKind : byte
    {
        Project = 0,
        App = 1,
        Issue = 2,
    }

    private readonly record struct LocalCleanupWork(CleanupKind Kind, string Target, AppKey? AppKey, string? Fingerprint);
}
