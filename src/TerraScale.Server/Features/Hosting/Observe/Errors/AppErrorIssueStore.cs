using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed partial class AppErrorIssueStore : IDisposable
{
    public const string Collection = "hosted_app_error_issues";
    public const int MaxNotesPerIssue = 50;
    public const int MaxReleasesPerIssue = 32;
    private const int PageSize = 500;

    private readonly DocumentEngine _engine;
    private readonly HostingDatabase _database;
    private readonly AppReleaseStore _releases;
    private readonly AppErrorStore _localStore;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, AppErrorIssueRecord> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<LocalCleanupWork> _pendingCleanups = new();
    private readonly IDisposable _localSub;
    private readonly IDisposable _remoteSub;
    private readonly IDisposable _restoreSub;
    private readonly IDisposable _deleteSub;

    public AppErrorIssueStore(
        DocumentEngine engine,
        HostingDatabase database,
        AppReleaseStore releases,
        AppErrorStore localStore,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(releases);
        ArgumentNullException.ThrowIfNull(localStore);
        ArgumentNullException.ThrowIfNull(time);
        _engine = engine;
        _database = database;
        _releases = releases;
        _localStore = localStore;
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
                new FieldDefinition("fingerprint", FieldType.Text, Required: true, MinLength: 32, MaxLength: 32),
                new FieldDefinition("status", FieldType.Text, Required: true, AllowedValues: [ErrorIssueStatuses.Open, ErrorIssueStatuses.Resolved, ErrorIssueStatuses.Ignored]),
                new FieldDefinition("type", FieldType.Text, Required: true, MaxLength: 128),
                new FieldDefinition("title", FieldType.Text, Required: true, MaxLength: 256),
                new FieldDefinition("culprit", FieldType.Text, Required: true, MaxLength: 256),
                new FieldDefinition("level", FieldType.Text, Required: true, AllowedValues: ["error", "warn"]),
                new FieldDefinition("source", FieldType.Text, Required: true, AllowedValues: ["auto", "telemetry", "browser"]),
                new FieldDefinition("assignee", FieldType.Text, MaxLength: 128),
                new FieldDefinition("first_seen", FieldType.DateTime, Required: true),
                new FieldDefinition("last_seen", FieldType.DateTime, Required: true),
                new FieldDefinition("first_release", FieldType.Text, Required: true, MaxLength: 128),
                new FieldDefinition("last_release", FieldType.Text, Required: true, MaxLength: 128),
                new FieldDefinition("releases", FieldType.Json, Required: true),
                new FieldDefinition("resolved_in_release", FieldType.Text, MaxLength: 128),
                new FieldDefinition("resolved_at", FieldType.DateTime),
                new FieldDefinition("resolved_release_created_at", FieldType.DateTime),
                new FieldDefinition("regression_count", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("last_regressed_at", FieldType.DateTime),
                new FieldDefinition("last_regressed_in_release", FieldType.Text, MaxLength: 128),
                new FieldDefinition("ignore_until", FieldType.DateTime),
                new FieldDefinition("ignore_until_count", FieldType.Whole, Min: 1),
                new FieldDefinition("ignore_base_count", FieldType.Whole, Min: 0),
                new FieldDefinition("ignore_until_next_release", FieldType.Bool, Required: true),
                new FieldDefinition("notes", FieldType.Json, Required: true),
                new FieldDefinition("alert_new_notified", FieldType.Bool, Required: true),
                new FieldDefinition("alert_regression_notified", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("updated_at", FieldType.DateTime, Required: true),
                new FieldDefinition("updated_by", FieldType.Text, Required: true, MinLength: 1, MaxLength: 128),
                new FieldDefinition("symbol_fingerprint", FieldType.Text, MaxLength: 32),
            ],
            [
                new IndexDefinition("hosted_app_error_issues_project", ["project_id"]),
                new IndexDefinition("hosted_app_error_issues_app", ["app_id"]),
                new IndexDefinition("hosted_app_error_issues_app_status", ["app_id", "status"]),
            ]);

    public async ValueTask ProcessPendingCleanupsAsync(CancellationToken cancellationToken)
    {
        while (_pendingCleanups.TryDequeue(out var work))
        {
            if (work.Kind == CleanupKind.Project)
            {
                await _localStore.DeleteProjectAsync(work.Target, cancellationToken).ConfigureAwait(false);
            }
            else if (work.Kind == CleanupKind.App && TryParseAppId(work.Target, out var key))
            {
                await _localStore.DeleteAppAsync(key, cancellationToken).ConfigureAwait(false);
            }
            else if (work.Kind == CleanupKind.Issue && work.AppKey is { } issueApp && work.Fingerprint is { } fp)
            {
                await _localStore.DeleteIssueAsync(issueApp, fp, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask<AppErrorIssueLoadOutcome> GetAsync(AppKey key, string fingerprint, CancellationToken cancellationToken)
    {
        var docId = ErrorIds.IssueDocId(key, fingerprint);
        if (_cache.TryGetValue(docId, out var cached))
        {
            return cached;
        }

        var outcome = await _engine.GetDocumentAsync(_database.DatabaseKey, Collection, docId, cancellationToken: cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument doc => Cache(docId, ReadRecord(doc)),
            DocumentNotFound or CollectionNotFound => new AppErrorNotFound("Error issue was not found."),
            EngineValidationFailure v => new AppErrorStorageFailure(v.Message),
            StorageFailure s => new AppErrorStorageFailure(s.Detail),
        };
    }

    public async ValueTask<IReadOnlyList<AppErrorIssueRecord>> ListByAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        var items = new List<AppErrorIssueRecord>();
        var after = string.Empty;
        while (true)
        {
            List<FilterNode> filters = [new FilterNode(FilterOperator.Eq, "app_id", JsonString(key.Id))];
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
                var record = ReadRecord(doc);
                Cache(doc.Id, record);
                items.Add(record);
            }

            if (page.Items.Count < PageSize)
            {
                break;
            }

            after = page.Items[^1].Id;
        }

        return items;
    }

    public async ValueTask<AppErrorIssueRecord?> FindBySymbolFingerprintAsync(
        AppKey key, string symbolFingerprint, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(symbolFingerprint))
        {
            return null;
        }

        var direct = await GetAsync(key, symbolFingerprint, cancellationToken).ConfigureAwait(false);
        if (direct is AppErrorIssueRecord directFound)
        {
            return directFound;
        }

        var all = await ListByAppAsync(key, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < all.Count; i++)
        {
            var rec = all[i];
            if (string.Equals(rec.SymbolFingerprint, symbolFingerprint, StringComparison.Ordinal)
                || string.Equals(rec.Fingerprint, symbolFingerprint, StringComparison.Ordinal))
            {
                return rec;
            }
        }

        return null;
    }

    public async ValueTask<AppErrorIssueSaveOutcome> UpgradeSymbolInfoAsync(
        AppKey key,
        string fingerprint,
        string symbolFingerprint,
        string title,
        string culprit,
        CancellationToken cancellationToken)
    {
        var loaded = await GetAsync(key, fingerprint, cancellationToken).ConfigureAwait(false);
        if (loaded is AppErrorStorageFailure storageFailure)
        {
            return storageFailure;
        }

        if (loaded is not AppErrorIssueRecord existing)
        {
            return new AppErrorStorageFailure("Error issue was not found.");
        }

        var updated = existing with
        {
            SymbolFingerprint = symbolFingerprint,
            Title = string.IsNullOrWhiteSpace(title) ? existing.Title : title,
            Culprit = string.IsNullOrWhiteSpace(culprit) ? existing.Culprit : culprit,
            UpdatedAt = _time.GetUtcNow(),
        };
        return await SaveAsync(key, updated, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AppErrorIssueSaveOutcome> SyncObservedAsync(
        AppErrorIssueDelta delta, long observedClusterTotalCount, CancellationToken cancellationToken, string? symbolFingerprint = null)
    {
        var now = _time.GetUtcNow();
        var loaded = await GetAsync(delta.Key, delta.Fingerprint, cancellationToken).ConfigureAwait(false);
        if (loaded is AppErrorStorageFailure storageFailure)
        {
            return storageFailure;
        }

        var existing = loaded is AppErrorIssueRecord found ? found : null;
        var firstSeen = delta.FirstSeenMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(delta.FirstSeenMs) : now;
        var lastSeen = delta.LastSeenMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(delta.LastSeenMs) : now;
        var lastRelease = string.IsNullOrEmpty(delta.LastRelease) ? "unknown" : delta.LastRelease;
        var firstRelease = string.IsNullOrEmpty(delta.FirstRelease) ? lastRelease : delta.FirstRelease;

        if (existing is null)
        {
            var created = new AppErrorIssueRecord(
                delta.Key.ProjectId, delta.Key.Name, delta.Fingerprint, ErrorIssueStatuses.Open,
                string.IsNullOrEmpty(delta.Type) ? "Error" : delta.Type,
                string.IsNullOrEmpty(delta.Title) ? "Unhandled error" : delta.Title,
                string.IsNullOrEmpty(delta.Culprit) ? "unknown" : delta.Culprit,
                delta.Level is "warn" ? "warn" : "error",
                delta.Source is "telemetry" or "browser" ? delta.Source : "auto",
                null, firstSeen, lastSeen, firstRelease, lastRelease,
                MergeReleases([], delta.Releases, lastRelease),
                null, null, null, 0, null, null, null, null, [], false, 0, now, "system",
                symbolFingerprint);
            return await SaveAsync(delta.Key, created, cancellationToken).ConfigureAwait(false);
        }

        var status = existing.Status;
        var regressionCount = existing.RegressionCount;
        var lastRegressedAt = existing.LastRegressedAt;
        var lastRegressedInRelease = existing.LastRegressedInRelease;
        var ignoreRule = existing.IgnoreRule;
        var ignoreBaseCount = existing.IgnoreBaseCount;

        if (status == ErrorIssueStatuses.Resolved)
        {
            var regressed = await IsStrictlyNewerReleaseAsync(
                delta.Key, lastRelease, existing.ResolvedInRelease,
                existing.ResolvedReleaseCreatedAt, existing.Releases, cancellationToken).ConfigureAwait(false);
            if (regressed)
            {
                status = ErrorIssueStatuses.Open;
                regressionCount++;
                lastRegressedAt = now;
                lastRegressedInRelease = lastRelease;
            }
        }
        else if (status == ErrorIssueStatuses.Ignored && ignoreRule is not null)
        {
            var reopen = (ignoreRule.UntilTime is { } until && now >= until)
                || (ignoreRule.UntilCount is { } untilCount && observedClusterTotalCount - (ignoreBaseCount ?? 0) >= untilCount)
                || (ignoreRule.UntilNextRelease && await IsStrictlyNewerReleaseAsync(
                    delta.Key, lastRelease, existing.LastRelease, existing.UpdatedAt, existing.Releases, cancellationToken).ConfigureAwait(false));
            if (reopen)
            {
                status = ErrorIssueStatuses.Open;
                ignoreRule = null;
                ignoreBaseCount = null;
            }
        }

        var upgradingSymbols = !string.IsNullOrEmpty(symbolFingerprint) && string.IsNullOrEmpty(existing.SymbolFingerprint);
        var updated = existing with
        {
            Status = status,
            Type = lastSeen >= existing.LastSeen && !string.IsNullOrEmpty(delta.Type) ? delta.Type : existing.Type,
            Title = (upgradingSymbols || lastSeen >= existing.LastSeen) && !string.IsNullOrEmpty(delta.Title) ? delta.Title : existing.Title,
            Culprit = (upgradingSymbols || lastSeen >= existing.LastSeen) && !string.IsNullOrEmpty(delta.Culprit) ? delta.Culprit : existing.Culprit,
            Level = lastSeen >= existing.LastSeen && delta.Level is "error" or "warn" ? delta.Level : existing.Level,
            FirstSeen = firstSeen < existing.FirstSeen ? firstSeen : existing.FirstSeen,
            LastSeen = lastSeen > existing.LastSeen ? lastSeen : existing.LastSeen,
            LastRelease = lastSeen >= existing.LastSeen ? lastRelease : existing.LastRelease,
            Releases = MergeReleases(existing.Releases, delta.Releases, lastRelease),
            RegressionCount = regressionCount,
            LastRegressedAt = lastRegressedAt,
            LastRegressedInRelease = lastRegressedInRelease,
            IgnoreRule = ignoreRule,
            IgnoreBaseCount = ignoreBaseCount,
            UpdatedAt = now,
            SymbolFingerprint = existing.SymbolFingerprint ?? symbolFingerprint,
        };

        return await SaveAsync(delta.Key, updated, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AppErrorIssueSaveOutcome> UpdateStateAsync(
        AppKey key, string fingerprint, UpdateErrorIssueRequest request, long currentTotalCount, string actor, CancellationToken cancellationToken)
    {
        var loaded = await GetAsync(key, fingerprint, cancellationToken).ConfigureAwait(false);
        var (existing, loadErr) = loaded switch
        {
            AppErrorIssueRecord found => (found, (AppErrorStorageFailure?)null),
            AppErrorNotFound => ((AppErrorIssueRecord?)null, new AppErrorStorageFailure("Error issue was not found.")),
            AppErrorStorageFailure failure => ((AppErrorIssueRecord?)null, failure),
        };
        if (existing is null)
        {
            return loadErr!.Value;
        }
        var now = _time.GetUtcNow();
        var nextStatus = request.Status ?? existing.Status;
        var nextAssignee = request.ClearAssignee
            ? null
            : request.Assignee is not null
                ? ErrorScrubber.SanitizeLine(request.Assignee.Trim(), 128)
                : existing.Assignee;
        if (string.IsNullOrWhiteSpace(nextAssignee))
        {
            nextAssignee = null;
        }

        var resolvedInRelease = existing.ResolvedInRelease;
        var resolvedAt = existing.ResolvedAt;
        var resolvedReleaseCreatedAt = existing.ResolvedReleaseCreatedAt;
        var ignoreRule = existing.IgnoreRule;
        var ignoreBaseCount = existing.IgnoreBaseCount;

        if (nextStatus == ErrorIssueStatuses.Resolved)
        {
            var rel = !string.IsNullOrWhiteSpace(request.ResolvedInRelease)
                ? request.ResolvedInRelease.Trim()
                : await ResolveCurrentOrLastReleaseAsync(key, existing.LastRelease, cancellationToken).ConfigureAwait(false);
            resolvedInRelease = rel;
            resolvedAt = now;
            resolvedReleaseCreatedAt = await ResolveReleaseCreatedAtAsync(key, rel, cancellationToken).ConfigureAwait(false) ?? now;
            ignoreRule = null;
            ignoreBaseCount = null;
        }
        else if (nextStatus == ErrorIssueStatuses.Ignored)
        {
            ignoreRule = request.IgnoreRule ?? existing.IgnoreRule;
            ignoreBaseCount = ignoreRule?.UntilCount is not null ? Math.Max(0, currentTotalCount) : null;
        }
        else if (nextStatus == ErrorIssueStatuses.Open)
        {
            ignoreRule = null;
            ignoreBaseCount = null;
            resolvedInRelease = null;
            resolvedAt = null;
            resolvedReleaseCreatedAt = null;
        }

        var next = existing with
        {
            Status = nextStatus,
            Assignee = nextAssignee,
            ResolvedInRelease = resolvedInRelease,
            ResolvedAt = resolvedAt,
            ResolvedReleaseCreatedAt = resolvedReleaseCreatedAt,
            IgnoreRule = ignoreRule,
            IgnoreBaseCount = ignoreBaseCount,
            UpdatedAt = now,
            UpdatedBy = SanitizeActor(actor),
        };

        return await SaveAsync(key, next, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AppErrorIssueSaveOutcome> AddNoteAsync(
        AppKey key, string fingerprint, string rawBody, string actor, CancellationToken cancellationToken)
    {
        var loaded = await GetAsync(key, fingerprint, cancellationToken).ConfigureAwait(false);
        var (existing, loadErr) = loaded switch
        {
            AppErrorIssueRecord found => (found, (AppErrorStorageFailure?)null),
            AppErrorNotFound => ((AppErrorIssueRecord?)null, new AppErrorStorageFailure("Error issue was not found.")),
            AppErrorStorageFailure failure => ((AppErrorIssueRecord?)null, failure),
        };
        if (existing is null)
        {
            return loadErr!.Value;
        }
        var now = _time.GetUtcNow();
        var cleanBody = ErrorScrubber.SanitizeMultiline(rawBody.Trim(), ErrorScrubber.MaxNoteBytes);
        var cleanActor = SanitizeActor(actor);
        var note = new AppErrorIssueNote(Guid.NewGuid().ToString("N")[..16], cleanActor, cleanBody, now);

        var notes = new List<AppErrorIssueNote>(existing.Notes.Count + 1);
        var start = Math.Max(0, existing.Notes.Count - (MaxNotesPerIssue - 1));
        for (var i = start; i < existing.Notes.Count; i++)
        {
            notes.Add(existing.Notes[i]);
        }

        notes.Add(note);
        return await SaveAsync(key, existing with { Notes = notes, UpdatedAt = now, UpdatedBy = cleanActor }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<AppErrorIssueSaveOutcome> MarkAlertNotifiedAsync(
        AppKey key, AppErrorIssueRecord existing, bool newIssueNotified, int regressionNotified, CancellationToken cancellationToken) =>
        SaveAsync(
            key,
            existing with
            {
                AlertNewNotified = existing.AlertNewNotified || newIssueNotified,
                AlertRegressionNotified = Math.Max(existing.AlertRegressionNotified, regressionNotified),
                UpdatedAt = _time.GetUtcNow(),
            },
            cancellationToken);

    public async ValueTask<bool> DeleteAsync(AppKey key, string fingerprint, CancellationToken cancellationToken)
    {
        var docId = ErrorIds.IssueDocId(key, fingerprint);
        _cache.TryRemove(docId, out _);
        return await _engine.DeleteDocumentAsync(_database.DatabaseKey, Collection, docId, cancellationToken).ConfigureAwait(false) is DocumentDeleted;
    }

    public async ValueTask<bool> IsStrictlyNewerReleaseAsync(
        AppKey key, string candidateRelease, string? baselineRelease, DateTimeOffset? baselineCreatedAt,
        IReadOnlyList<string> previouslySeenReleases, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(candidateRelease) || string.Equals(candidateRelease, baselineRelease, StringComparison.Ordinal))
        {
            return false;
        }

        var candidateCreated = await ResolveReleaseCreatedAtAsync(key, candidateRelease, cancellationToken).ConfigureAwait(false);
        var resolvedCreated = baselineCreatedAt;
        if (resolvedCreated is null && !string.IsNullOrWhiteSpace(baselineRelease))
        {
            resolvedCreated = await ResolveReleaseCreatedAtAsync(key, baselineRelease, cancellationToken).ConfigureAwait(false);
        }

        if (candidateCreated is { } candTs && resolvedCreated is { } baseTs)
        {
            return candTs > baseTs;
        }

        for (var i = 0; i < previouslySeenReleases.Count; i++)
        {
            if (string.Equals(previouslySeenReleases[i], candidateRelease, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return (candidateCreated is not null && resolvedCreated is null)
            || (candidateCreated is null && resolvedCreated is { } b && _time.GetUtcNow() > b);
    }

    public async ValueTask<DateTimeOffset?> ResolveReleaseCreatedAtAsync(AppKey key, string release, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(release))
        {
            return null;
        }

        var appRecord = await _releases.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (appRecord is AppReleaseAppRecord found)
        {
            for (var i = 0; i < found.Releases.Count; i++)
            {
                if (string.Equals(found.Releases[i].Version, release, StringComparison.Ordinal))
                {
                    return found.Releases[i].CreatedAt;
                }
            }
        }

        return await _localStore.GetReleaseFirstSeenAsync(key, release, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _localSub.Dispose();
        _remoteSub.Dispose();
        _restoreSub.Dispose();
        _deleteSub.Dispose();
    }

    private async ValueTask<string> ResolveCurrentOrLastReleaseAsync(AppKey key, string fallback, CancellationToken cancellationToken)
    {
        var appRecord = await _releases.GetAsync(key, cancellationToken).ConfigureAwait(false);
        return appRecord is AppReleaseAppRecord found && !string.IsNullOrEmpty(found.Version) ? found.Version : fallback;
    }

    private async ValueTask<AppErrorIssueSaveOutcome> SaveAsync(AppKey key, AppErrorIssueRecord record, CancellationToken cancellationToken)
    {
        var docId = ErrorIds.IssueDocId(key, record.Fingerprint);
        var payload = BuildPayload(key, record);
        var outcome = await _engine.UpsertDocumentAsync(_database.DatabaseKey, Collection, docId, payload, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument => Cache(docId, record),
            CollectionNotFound => new AppErrorStorageFailure("Error issue storage is not initialized."),
            DocumentNotFound => new AppErrorStorageFailure("Error issue target was not found."),
            EngineValidationFailure v => new AppErrorStorageFailure(v.Message),
            UniqueConstraintFailure u => new AppErrorStorageFailure(u.Detail),
            ForeignKeyFailure fk => new AppErrorStorageFailure(fk.Detail),
            StorageFailure s => new AppErrorStorageFailure(s.Detail),
        };
    }

    private AppErrorIssueRecord Cache(string docId, AppErrorIssueRecord record)
    {
        _cache[docId] = record;
        return record;
    }
}
