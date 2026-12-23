using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed record KeyTenantReach(
    string TenantId,
    string TenantType,
    string Via,
    DateTimeOffset FirstAt,
    DateTimeOffset LastAt);

public sealed record KeyTenantReachResponse(string KeyId, IReadOnlyList<KeyTenantReach> Items, int RetentionDays)
{
    public bool Incomplete { get; init; }
}

public readonly union KeyTenantReachOutcome(KeyTenantReachResponse, SystemStorageError);

public sealed partial class SystemStore
{
    public const string KeyTenantReachCol = "api_key_tenant_reach";
    public const int TenantReachRetentionDays = 90;

    private const int MaxTrackedReach = 20_000;
    private const int MaxReachRows = 500;
    private const int MaxPendingReach = 2_000;
    private const string ReachKeyField = "key_id";
    private const string ReachLastField = "last_at";

    private static readonly TimeSpan ReachInterval = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _reachSeen = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingReach> _reachPending = new(StringComparer.Ordinal);
    private int _reachFlushing;
    private long _reachEvictedAt;
    private long _reachDropped;

    private sealed record PendingReach(string ProjectId, string KeyId, string TenantId, string TenantType, string Via, DateTimeOffset At, bool First);

    private ValueTask EnsureTenantReachAsync(CancellationToken cancellationToken) =>
        EnsureCollectionAsync(new CreateCollectionRequest(
            KeyTenantReachCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Text, Required: true),
                new FieldDefinition(ReachKeyField, FieldType.Text, Required: true),
                new FieldDefinition("tenant_id", FieldType.Text, Required: true),
                new FieldDefinition("tenant_type", FieldType.Text),
                new FieldDefinition("via", FieldType.Text),
                new FieldDefinition("first_at", FieldType.DateTime),
                new FieldDefinition(ReachLastField, FieldType.DateTime),
            ],
            Indexes:
            [
                new IndexDefinition("reach_key_last", [ReachKeyField, ReachLastField]),
                new IndexDefinition("reach_last", [ReachLastField]),
                new IndexDefinition("reach_tenant", ["tenant_id"]),
            ]), cancellationToken);

    internal void RecordTenantReach(AuthenticatedApiKey key, TenantInfo tenant)
    {
        var now = timeProvider.GetUtcNow();
        var via = key.IsTenantToken ? "token" : "key";
        var id = $"reach_{key.KeyId}_{tenant.Id}_{via}";
        var known = _reachSeen.TryGetValue(id, out var seen);
        if (known && now - seen < ReachInterval)
        {
            return;
        }

        var track = known || _reachSeen.Count < MaxTrackedReach || EvictStaleReach(now);
        if (!_reachPending.ContainsKey(id) && _reachPending.Count >= MaxPendingReach)
        {
            Interlocked.Increment(ref _reachDropped);
            return;
        }

        if (track)
        {
            _reachSeen[id] = now;
        }

        _reachPending[id] = new PendingReach(key.ProjectId, key.KeyId, tenant.Id, tenant.Type, via, now, !known);
        if (Interlocked.CompareExchange(ref _reachFlushing, 1, 0) == 0)
        {
            _ = FlushTenantReachAsync();
        }
    }

    private bool EvictStaleReach(DateTimeOffset now)
    {
        var last = Interlocked.Read(ref _reachEvictedAt);
        if (now.UtcTicks - last < ReachInterval.Ticks / 10
            || Interlocked.CompareExchange(ref _reachEvictedAt, now.UtcTicks, last) != last)
        {
            return _reachSeen.Count < MaxTrackedReach;
        }

        foreach (var entry in _reachSeen)
        {
            if (now - entry.Value >= ReachInterval && !_reachPending.ContainsKey(entry.Key))
            {
                _reachSeen.TryRemove(entry);
            }
        }

        return _reachSeen.Count < MaxTrackedReach;
    }

    private async Task FlushTenantReachAsync()
    {
        await Task.Yield();
        while (true)
        {
            try
            {
                foreach (var id in _reachPending.Keys)
                {
                    if (_reachPending.TryRemove(id, out var pending))
                    {
                        await WriteTenantReachAsync(id, pending);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _reachFlushing, 0);
            }

            if (_reachPending.IsEmpty || Interlocked.CompareExchange(ref _reachFlushing, 1, 0) != 0)
            {
                return;
            }
        }
    }

    private async Task WriteTenantReachAsync(string id, PendingReach pending)
    {
        var now = pending.At;
        var fields = new Dictionary<string, object?>
        {
            ["project_id"] = pending.ProjectId,
            [ReachKeyField] = pending.KeyId,
            ["tenant_id"] = pending.TenantId,
            ["tenant_type"] = pending.TenantType,
            ["via"] = pending.Via,
            [ReachLastField] = FormatInstant(now),
        };
        if (pending.First)
        {
            var existing = await engine.GetDocumentAsync(SystemDb, KeyTenantReachCol, id, cancellationToken: CancellationToken.None);
            fields["first_at"] = existing is StoredDocument doc && OptionalInstant(doc, "first_at") is { } firstAt
                ? FormatInstant(firstAt)
                : FormatInstant(now);
        }

        var written = await engine.UpsertDocumentAsync(SystemDb, KeyTenantReachCol, id, BuildJson(fields), CancellationToken.None);
        var stored = written switch
        {
            StoredDocument => true,
            DocumentNotFound => false,
            CollectionNotFound => false,
            EngineValidationFailure => false,
            UniqueConstraintFailure => false,
            ForeignKeyFailure => false,
            StorageFailure => false,
        };
        if (!stored)
        {
            _reachSeen.TryRemove(id, out _);
        }
    }

    public async ValueTask<KeyTenantReachOutcome> ListTenantReachAsync(string projectId, string keyId, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, ReachKeyField, ToElement(keyId)),
                new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
            ]);
        var res = await engine.QueryAsync(
            SystemDb,
            KeyTenantReachCol,
            new QueryRequest(Where: filter, Sort: [new SortSpec(ReachLastField, SortDirection.Desc)], Limit: MaxReachRows, IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse page => new KeyTenantReachResponse(
                keyId,
                [.. page.Items.Select(static doc => new KeyTenantReach(
                    GetString(doc, "tenant_id"),
                    GetOptionalString(doc, "tenant_type") ?? string.Empty,
                    GetOptionalString(doc, "via") ?? "key",
                    OptionalInstant(doc, "first_at") ?? doc.CreatedAt,
                    OptionalInstant(doc, ReachLastField) ?? doc.UpdatedAt))],
                TenantReachRetentionDays)
            {
                Incomplete = Interlocked.Read(ref _reachDropped) > 0,
            },
            CollectionNotFound => new KeyTenantReachResponse(keyId, [], TenantReachRetentionDays),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public ValueTask<int> PruneTenantReachAsync(DateTimeOffset cutoff, CancellationToken cancellationToken) =>
        DeleteMatchingAsync(KeyTenantReachCol, new FilterNode(FilterOperator.Lt, ReachLastField, ToElement(FormatInstant(cutoff))), ReachLastField, cancellationToken);

    private async ValueTask ForgetTenantReachAsync(string tenantId, CancellationToken cancellationToken)
    {
        int removed;
        do
        {
            removed = await DeleteMatchingAsync(KeyTenantReachCol, new FilterNode(FilterOperator.Eq, "tenant_id", ToElement(tenantId)), "id", cancellationToken);
        }
        while (removed == MaxReachRows);
    }

    private async ValueTask<int> DeleteMatchingAsync(string collection, FilterNode filter, string sortField, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemDb,
            collection,
            new QueryRequest(Where: filter, Sort: [new SortSpec(sortField)], Limit: MaxReachRows, IncludeTotal: false),
            cancellationToken);
        if (res is not QueryResponse page)
        {
            return 0;
        }

        var removed = 0;
        foreach (var doc in page.Items)
        {
            if (await engine.DeleteDocumentAsync(SystemDb, collection, doc.Id, cancellationToken) is DocumentDeleted)
            {
                removed++;
            }
        }

        return removed;
    }
}
