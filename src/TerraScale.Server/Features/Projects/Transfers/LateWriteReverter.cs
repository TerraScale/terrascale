using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed record RecentSwitch(string TransferId, string ProjectId, long FenceStartMs, long SwitchedAtMs, IReadOnlyList<string> LaggingNodes, long? CaughtUpAtMs)
{
    public bool Covers(long at, string? originNode) =>
        at >= FenceStartMs
        && (at <= SwitchedAtMs
            || (originNode is { } node && LaggingNodes.Contains(node, StringComparer.Ordinal) && (CaughtUpAtMs is not { } caughtUp || at <= caughtUp)));
}

public sealed record LateWrite(string Collection, string DocumentId, string ProjectId, string OriginNode, RecentSwitch Switch);

public sealed partial class LateWriteReverter : BackgroundService
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    private static readonly FrozenSet<string> Controlled = FrozenSet.ToFrozenSet(
        [SystemStore.ApiKeysCol, ProjectTeamStore.MembersCollection, ProjectTeamStore.InvitesCollection, WebhookStore.WebhooksCollection],
        StringComparer.Ordinal);

    private readonly DocumentEngine _engine;
    private readonly TransferStore _store;
    private readonly SystemStore _systemStore;
    private readonly TransferAudit _audit;
    private readonly ProjectAuthority _authority;
    private readonly TimeProvider _time;
    private readonly ILogger<LateWriteReverter> _logger;
    private readonly IDisposable _remote;
    private readonly IDisposable _local;
    private readonly ConcurrentQueue<LateWrite> _queue = new();
    private readonly CoalescingSignal _signal = new(singleReader: true);
    private FrozenDictionary<string, RecentSwitch> _recent = FrozenDictionary<string, RecentSwitch>.Empty;
    private int _reload = 1;

    public LateWriteReverter(
        DocumentEngine engine,
        TransferStore store,
        SystemStore systemStore,
        TransferAudit audit,
        ProjectAuthority authority,
        TimeProvider time,
        ILogger<LateWriteReverter> logger)
    {
        _engine = engine;
        _store = store;
        _systemStore = systemStore;
        _audit = audit;
        _authority = authority;
        _time = time;
        _logger = logger;
        _remote = engine.AddRemoteApplyListener(Applied);
        _local = engine.AddLocalCommitListener(Committed);
    }

    public override void Dispose()
    {
        _remote.Dispose();
        _local.Dispose();
        base.Dispose();
    }

    private void Committed(CommittedOpBatch batch)
    {
        if (batch.DatabaseKey == SystemStore.SystemDb && batch.Entries.Any(static entry => entry.Collection == TransferStore.Collection))
        {
            Volatile.Write(ref _reload, 1);
            _signal.Set();
        }
    }

    private void Applied(CommittedOpBatch batch)
    {
        if (batch.DatabaseKey != SystemStore.SystemDb)
        {
            return;
        }

        var recent = Volatile.Read(ref _recent);
        foreach (var entry in batch.Entries)
        {
            if (entry.Collection == TransferStore.Collection)
            {
                Volatile.Write(ref _reload, 1);
                _signal.Set();
                continue;
            }

            if (recent.Count == 0 || entry.DocId is not { } docId || !Controlled.Contains(entry.Collection) || entry.Kind is not (OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpsert))
            {
                continue;
            }

            if (ProjectOf(entry.Payload) is not { } projectId || !recent.TryGetValue(projectId, out var recentSwitch))
            {
                continue;
            }

            var at = HybridLogicalClock.PhysicalMs(entry.Hlc);
            if (recentSwitch.Covers(at, entry.OriginNode))
            {
                _queue.Enqueue(new LateWrite(entry.Collection, docId, projectId, entry.OriginNode, recentSwitch));
                _signal.Set();
            }
        }
    }

    private static string? ProjectOf(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return Find(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Find(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (element.TryGetProperty("project_id", out var direct) && direct.ValueKind == JsonValueKind.String)
        {
            return direct.GetString();
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object && Find(property.Value) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _signal.Set();
            while (await _signal.WaitForSignalAsync(stoppingToken))
            {
                _signal.TryConsume();
                if (Interlocked.Exchange(ref _reload, 0) == 1)
                {
                    await ReloadAsync(stoppingToken);
                }

                while (_queue.TryDequeue(out var late))
                {
                    if (_authority.IsLocalAuthority)
                    {
                        await RevertAsync(late, stoppingToken);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask ReloadAsync(CancellationToken cancellationToken)
    {
        var completed = await _store.ListCompletedSinceAsync(_time.GetUtcNow() - Window, cancellationToken);
        if (completed is not IReadOnlyList<ProjectTransfer> list)
        {
            Volatile.Write(ref _reload, 1);
            return;
        }

        var next = new Dictionary<string, RecentSwitch>(StringComparer.Ordinal);
        foreach (var transfer in list)
        {
            if (transfer is { FenceStart: { } start, SwitchedAt: { } switched }
                && (!next.TryGetValue(transfer.ProjectId, out var known) || known.SwitchedAtMs < switched.ToUnixTimeMilliseconds()))
            {
                next[transfer.ProjectId] = new RecentSwitch(
                    transfer.Id,
                    transfer.ProjectId,
                    start.ToUnixTimeMilliseconds(),
                    switched.ToUnixTimeMilliseconds(),
                    TransferLag.Nodes(transfer.LaggingNodes),
                    transfer.CaughtUpAt?.ToUnixTimeMilliseconds());
            }
        }

        Volatile.Write(ref _recent, next.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private async ValueTask RevertAsync(LateWrite late, CancellationToken cancellationToken)
    {
        string? failure;
        if (late.Collection == SystemStore.ApiKeysCol)
        {
            failure = await _systemStore.RevokeApiKeyAsync(late.ProjectId, late.DocumentId, cancellationToken) switch
            {
                ApiKeyRevoked => null,
                SystemNotFound => null,
                SystemStorageError s => s.Message,
            };
        }
        else
        {
            failure = await _engine.DeleteDocumentAsync(SystemStore.SystemDb, late.Collection, late.DocumentId, cancellationToken) switch
            {
                DocumentDeleted => null,
                DocumentNotFound => null,
                CollectionNotFound => null,
                ForeignKeyFailure fk => fk.Detail,
                StorageFailure s => s.Detail,
            };
        }

        if (failure is not null)
        {
            LogRevertFailed(_logger, late.Collection, late.DocumentId, failure);
            return;
        }

        LogReverted(_logger, late.Collection, late.DocumentId, late.OriginNode, late.Switch.TransferId);
        if (await _store.GetAsync(late.Switch.TransferId, cancellationToken) is ProjectTransfer transfer)
        {
            await _audit.LateWriteRevertedAsync(transfer, late.Collection, late.DocumentId, late.OriginNode, cancellationToken);
        }
    }

    [LoggerMessage(EventId = 8381, Level = LogLevel.Warning, Message = "Reverted a change to {Collection}/{DocumentId} that {Node} accepted while project transfer {TransferId} was switching")]
    private static partial void LogReverted(ILogger logger, string collection, string documentId, string node, string transferId);

    [LoggerMessage(EventId = 8382, Level = LogLevel.Warning, Message = "Could not revert late change to {Collection}/{DocumentId}: {Failure}")]
    private static partial void LogRevertFailed(ILogger logger, string collection, string documentId, string failure);
}
