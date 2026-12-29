using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Abuse;

public sealed class AppSuspensionStore : IDisposable
{
    public const string Collection = TerraScale.Ui.Runtime.HostingCollections.AppSuspensions;
    public const int MaxReasonLength = 500;
    private const int ScanPageSize = 500;

    private sealed record Snapshot(
        long Epoch,
        FrozenDictionary<string, AppSuspensionInfo> Projects,
        FrozenDictionary<AppKey, AppSuspensionInfo> Apps,
        IReadOnlyList<AppSuspensionInfo> Ordered);

    private readonly DocumentEngine _engine;
    private readonly HostingDatabase _database;
    private readonly TimeProvider _time;
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly IDisposable _restored;
    private readonly Lock _loadGate = new();
    private readonly ConcurrentDictionary<CallbackRegistration, byte> _callbacks = [];
    private Snapshot? _snapshot;
    private Task<Snapshot?>? _loading;
    private long _epoch = 1;
    private int _disposed;

    public AppSuspensionStore(DocumentEngine engine, HostingDatabase database, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(time);
        _engine = engine;
        _database = database;
        _time = time;
        _local = engine.AddLocalCommitListener(OnCommitted);
        _remote = engine.AddRemoteApplyListener(OnCommitted);
        _restored = engine.AddDatabaseRestoredListener(restored =>
        {
            if (restored.DatabaseKey == _database.DatabaseKey)
            {
                Interlocked.Increment(ref _epoch);
            }
        });
    }

    public static CreateCollectionRequest Definitions(FieldDefinition project) =>
        new(
            Collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("scope", FieldType.Text, Required: true, MinLength: 3, MaxLength: 16),
                new FieldDefinition("app_name", FieldType.Text, Required: true, MinLength: 0, MaxLength: 64),
                new FieldDefinition("reason", FieldType.Text, Required: true, MinLength: 1, MaxLength: MaxReasonLength),
                new FieldDefinition("suspended_by", FieldType.Text, Required: true, MinLength: 1, MaxLength: 128),
                new FieldDefinition("suspended_at", FieldType.Text, Required: true, MinLength: 1, MaxLength: 40),
            ],
            [
                new IndexDefinition("hosted_app_suspensions_project", ["project_id"]),
                new IndexDefinition("hosted_app_suspensions_project_app", ["project_id", "app_name"], Unique: true),
            ]);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _local.Dispose();
        _remote.Dispose();
        _restored.Dispose();
    }

    public IDisposable Subscribe(Action<AppSuspensionEvent> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var registration = new CallbackRegistration(this, callback);
        _callbacks.TryAdd(registration, 0);
        return registration;
    }

    public async ValueTask<AppSuspensionState> CheckProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return new AppSuspensionStorageError("Suspensions could not be loaded.");
        }

        return snapshot.Projects.TryGetValue(projectId, out var info)
            ? new AppIsSuspended(info)
            : new AppNotSuspended();
    }

    public async ValueTask<AppSuspensionState> CheckAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return new AppSuspensionStorageError("Suspensions could not be loaded.");
        }

        if (snapshot.Projects.TryGetValue(key.ProjectId, out var projectInfo))
        {
            return new AppIsSuspended(projectInfo);
        }

        return snapshot.Apps.TryGetValue(key, out var appInfo)
            ? new AppIsSuspended(appInfo)
            : new AppNotSuspended();
    }

    public async ValueTask<AppSuspensionListOutcome> ListAllAsync(CancellationToken cancellationToken)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return snapshot is null
            ? new AppSuspensionStorageError("Suspensions could not be loaded.")
            : new AppSuspensionListResponse(snapshot.Ordered);
    }

    public async ValueTask<ProjectAppSuspensionsOutcome> GetForProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return new AppSuspensionStorageError("Suspensions could not be loaded.");
        }

        snapshot.Projects.TryGetValue(projectId, out var projectSuspension);
        List<AppSuspensionInfo>? apps = null;
        for (var i = 0; i < snapshot.Ordered.Count; i++)
        {
            var item = snapshot.Ordered[i];
            if (string.Equals(item.ProjectId, projectId, StringComparison.Ordinal)
                && string.Equals(item.Scope, AppSuspensionScopes.App, StringComparison.Ordinal))
            {
                (apps ??= []).Add(item);
            }
        }

        return new ProjectAppSuspensionsResponse(projectId, projectSuspension, apps is null ? [] : apps);
    }

    public ValueTask<AppSuspensionWriteOutcome> SuspendProjectAsync(
        string projectId,
        string? reason,
        string actorUserId,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return ValueTask.FromResult<AppSuspensionWriteOutcome>(
                new AppSuspensionInvalid("validation_error", "Invalid project ID."));
        }

        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return ValueTask.FromResult<AppSuspensionWriteOutcome>(
                new AppSuspensionInvalid("platform_project_protected", "The internal platform project cannot be suspended."));
        }

        if (ValidateReason(reason) is not { } cleanReason)
        {
            return ValueTask.FromResult<AppSuspensionWriteOutcome>(
                new AppSuspensionInvalid("validation_error", $"reason is required and must be 1-{MaxReasonLength} characters."));
        }

        return WriteAsync(
            ProjectDocId(projectId),
            projectId,
            AppSuspensionScopes.Project,
            string.Empty,
            cleanReason,
            actorUserId,
            cancellationToken);
    }

    public ValueTask<AppSuspensionWriteOutcome> SuspendAppAsync(
        AppKey key,
        string? reason,
        string actorUserId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return ValueTask.FromResult<AppSuspensionWriteOutcome>(
                new AppSuspensionInvalid("validation_error", "Invalid project ID or app name."));
        }

        if (PlatformIdentity.IsPlatformProject(key.ProjectId))
        {
            return ValueTask.FromResult<AppSuspensionWriteOutcome>(
                new AppSuspensionInvalid("platform_project_protected", "Apps on the internal platform project cannot be suspended."));
        }

        if (ValidateReason(reason) is not { } cleanReason)
        {
            return ValueTask.FromResult<AppSuspensionWriteOutcome>(
                new AppSuspensionInvalid("validation_error", $"reason is required and must be 1-{MaxReasonLength} characters."));
        }

        return WriteAsync(
            AppDocId(key),
            key.ProjectId,
            AppSuspensionScopes.App,
            key.Name,
            cleanReason,
            actorUserId,
            cancellationToken);
    }

    public ValueTask<AppSuspensionClearOutcome> ResumeProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return ValueTask.FromResult<AppSuspensionClearOutcome>(
                new AppSuspensionInvalid("validation_error", "Invalid project ID."));
        }

        return DeleteAsync(ProjectDocId(projectId), appName: null, cancellationToken);
    }

    public ValueTask<AppSuspensionClearOutcome> ResumeAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!Identifiers.IsValidDocumentId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return ValueTask.FromResult<AppSuspensionClearOutcome>(
                new AppSuspensionInvalid("validation_error", "Invalid project ID or app name."));
        }

        return DeleteAsync(AppDocId(key), key.Name, cancellationToken);
    }

    private async ValueTask<AppSuspensionWriteOutcome> WriteAsync(
        string docId,
        string projectId,
        string scope,
        string appName,
        string reason,
        string actorUserId,
        CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var payload = JsonSerializer.SerializeToElement(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["project_id"] = projectId,
                ["scope"] = scope,
                ["app_name"] = appName,
                ["reason"] = reason,
                ["suspended_by"] = actorUserId,
                ["suspended_at"] = now.ToString("O", CultureInfo.InvariantCulture),
            },
            HostingJson.Options);

        var result = await _engine.UpsertDocumentAsync(_database.DatabaseKey, Collection, docId, payload, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            StoredDocument doc => await FinishWriteAsync(doc, projectId, appName.Length == 0 ? null : appName, cancellationToken).ConfigureAwait(false),
            CollectionNotFound => new AppSuspensionStorageError("Suspension store is not initialized."),
            DocumentNotFound => new AppSuspensionNotFound("Suspension record not found."),
            EngineValidationFailure invalid => new AppSuspensionInvalid("validation_error", invalid.Message),
            UniqueConstraintFailure => new AppSuspensionStorageError("Suspension record conflicted."),
            ForeignKeyFailure => new AppSuspensionNotFound("Project not found."),
            StorageFailure => new AppSuspensionStorageError("Could not persist suspension."),
        };
    }

    private async ValueTask<AppSuspensionWriteOutcome> FinishWriteAsync(
        StoredDocument doc,
        string projectId,
        string? appName,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _epoch);
        _ = await ForceReloadAsync(cancellationToken).ConfigureAwait(false);
        return ToInfo(doc) ?? new AppSuspensionInfo(
            doc.Id,
            projectId,
            appName is null ? AppSuspensionScopes.Project : AppSuspensionScopes.App,
            appName,
            ReadString(doc.Data, "reason") ?? string.Empty,
            ReadString(doc.Data, "suspended_by") ?? string.Empty,
            doc.UpdatedAt);
    }

    private async ValueTask<AppSuspensionClearOutcome> DeleteAsync(
        string docId,
        string? appName,
        CancellationToken cancellationToken)
    {
        var result = await _engine.DeleteDocumentAsync(_database.DatabaseKey, Collection, docId, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            DocumentDeleted => await FinishDeleteAsync(cancellationToken).ConfigureAwait(false),
            DocumentNotFound => new AppSuspensionNotFound(appName is null ? "Project apps are not suspended." : "App is not suspended."),
            CollectionNotFound => new AppSuspensionStorageError("Suspension store is not initialized."),
            ForeignKeyFailure => new AppSuspensionStorageError("Suspension could not be removed."),
            StorageFailure => new AppSuspensionStorageError("Could not remove suspension."),
        };
    }

    private async ValueTask<AppSuspensionClearOutcome> FinishDeleteAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _epoch);
        _ = await ForceReloadAsync(cancellationToken).ConfigureAwait(false);
        return new AppSuspensionCleared();
    }

    private ValueTask<Snapshot?> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref _snapshot);
        var epoch = Volatile.Read(ref _epoch);
        if (current is not null && current.Epoch == epoch)
        {
            return ValueTask.FromResult<Snapshot?>(current);
        }

        return LoadSharedAsync(cancellationToken);
    }

    private Task<Snapshot?> ForceReloadAsync(CancellationToken cancellationToken)
    {
        return LoadSharedAsync(cancellationToken).AsTask();
    }

    private async ValueTask<Snapshot?> LoadSharedAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task<Snapshot?> task;
            lock (_loadGate)
            {
                var targetEpoch = Volatile.Read(ref _epoch);
                if (_snapshot is { } ready && ready.Epoch == targetEpoch)
                {
                    return ready;
                }

                if (_loading is null || _loading.IsCompleted)
                {
                    _loading = QueryAllAsync(targetEpoch, CancellationToken.None);
                }

                task = _loading;
            }

            var loaded = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (loaded is null)
            {
                return null;
            }

            if (loaded.Epoch == Volatile.Read(ref _epoch))
            {
                Volatile.Write(ref _snapshot, loaded);
                return loaded;
            }
        }
    }

    private async Task<Snapshot?> QueryAllAsync(long epoch, CancellationToken cancellationToken)
    {
        var projects = new Dictionary<string, AppSuspensionInfo>(StringComparer.Ordinal);
        var apps = new Dictionary<AppKey, AppSuspensionInfo>();
        var ordered = new List<AppSuspensionInfo>();
        string? cursor = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            var query = new QueryRequest(
                Sort: [new SortSpec("suspended_at", SortDirection.Desc)],
                Limit: ScanPageSize,
                Cursor: cursor,
                IncludeTotal: false);
            var response = await _engine.QueryAsync(_database.DatabaseKey, Collection, query, cancellationToken).ConfigureAwait(false);
            if (response is not QueryResponse page)
            {
                return null;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                if (ToInfo(page.Items[i]) is not { } info)
                {
                    continue;
                }

                ordered.Add(info);
                if (string.Equals(info.Scope, AppSuspensionScopes.Project, StringComparison.Ordinal))
                {
                    projects[info.ProjectId] = info;
                }
                else if (info.AppName is { Length: > 0 } name)
                {
                    apps[new AppKey(info.ProjectId, name)] = info;
                }
            }

            if (string.IsNullOrEmpty(page.NextCursor))
            {
                break;
            }

            cursor = page.NextCursor;
        }

        return new Snapshot(
            epoch,
            projects.ToFrozenDictionary(StringComparer.Ordinal),
            apps.ToFrozenDictionary(),
            ordered);
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (Volatile.Read(ref _disposed) != 0 || batch.DatabaseKey != _database.DatabaseKey)
        {
            return;
        }

        List<AppSuspensionEvent>? events = null;
        var touched = false;
        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (!string.Equals(entry.Collection, Collection, StringComparison.Ordinal))
            {
                continue;
            }

            touched = true;
            if (entry.DocId is { Length: > 0 } docId && TryParseDocId(docId, out var projectId, out var appName))
            {
                var deleted = string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal);
                (events ??= []).Add(new AppSuspensionEvent(projectId, appName, !deleted));
            }
        }

        if (!touched)
        {
            return;
        }

        Interlocked.Increment(ref _epoch);
        if (events is not null)
        {
            for (var i = 0; i < events.Count; i++)
            {
                Notify(events[i]);
            }
        }
    }

    private void Notify(AppSuspensionEvent evt)
    {
        foreach (var registration in _callbacks.Keys)
        {
            registration.Invoke(evt);
        }
    }

    public static string? ValidateReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        var trimmed = reason.Trim();
        if (trimmed.Length is 0 or > MaxReasonLength)
        {
            return null;
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            if (char.IsControl(trimmed[i]))
            {
                return null;
            }
        }

        return trimmed;
    }

    internal static string ProjectDocId(string projectId) => "proj_" + projectId;

    internal static string AppDocId(AppKey key) => $"app_{key.ProjectId}_{key.Name}";

    private static bool TryParseDocId(string docId, out string projectId, out string? appName)
    {
        projectId = string.Empty;
        appName = null;
        if (docId.StartsWith("proj_", StringComparison.Ordinal))
        {
            var id = docId[5..];
            if (Identifiers.IsValidDocumentId(id))
            {
                projectId = id;
                return true;
            }

            return false;
        }

        if (docId.StartsWith("app_", StringComparison.Ordinal))
        {
            var rest = docId[4..];
            var sep = rest.LastIndexOf('_');
            if (sep > 0 && sep < rest.Length - 1)
            {
                var id = rest[..sep];
                var name = rest[(sep + 1)..];
                if (Identifiers.IsValidDocumentId(id) && AppOrigins.IsValidName(name))
                {
                    projectId = id;
                    appName = name;
                    return true;
                }
            }
        }

        return false;
    }

    private static AppSuspensionInfo? ToInfo(StoredDocument doc)
    {
        var projectId = ReadString(doc.Data, "project_id");
        var scope = ReadString(doc.Data, "scope");
        var appName = ReadString(doc.Data, "app_name");
        var reason = ReadString(doc.Data, "reason");
        var suspendedBy = ReadString(doc.Data, "suspended_by");
        var suspendedAtText = ReadString(doc.Data, "suspended_at");
        if (string.IsNullOrEmpty(projectId) || string.IsNullOrEmpty(scope) || string.IsNullOrEmpty(reason) || string.IsNullOrEmpty(suspendedBy))
        {
            return null;
        }

        var suspendedAt = suspendedAtText is not null
            && DateTimeOffset.TryParse(suspendedAtText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : doc.UpdatedAt;
        return new AppSuspensionInfo(
            doc.Id,
            projectId,
            scope,
            string.IsNullOrEmpty(appName) ? null : appName,
            reason,
            suspendedBy,
            suspendedAt);
    }

    private static string? ReadString(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private sealed class CallbackRegistration(AppSuspensionStore owner, Action<AppSuspensionEvent> callback) : IDisposable
    {
        private readonly Lock _gate = new();
        private bool _disposed;

        internal void Invoke(AppSuspensionEvent change)
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    try
                    {
                        callback(change);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
            }

            owner._callbacks.TryRemove(this, out _);
        }
    }
}
