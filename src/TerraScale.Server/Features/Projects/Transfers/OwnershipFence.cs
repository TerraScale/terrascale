using System.Collections.Frozen;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed record FenceEntry(string TransferId, string ProjectId, string FromUserId, long Version, string State, DateTimeOffset FenceStart, string Kind = TransferKinds.User)
{
    public bool SupportHold => Kind == TransferKinds.Admin && State == TransferStates.Pending;
}

public sealed partial class OwnershipFence : BackgroundService, IServerInitializer
{
    public const string SwitchingCode = "ownership_switching";
    public const string SupportHoldMessage = "TerraScale support is moving this project to another account. Until that transfer ends, changes to its name, keys, members and settings are paused, and so are writes from the current owner's sessions. Reads keep working. To contest it, reply to the email about it or write to support@terrascale.tech.";

    public static readonly TimeSpan Lead = TimeSpan.FromSeconds(30);

    private readonly TransferStore _store;
    private readonly RealtimeAdmission _admission;
    private readonly TimeProvider _time;
    private readonly ILogger<OwnershipFence> _logger;
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly CoalescingSignal _dirty = new(singleReader: true);
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly Dictionary<string, long> _confirmed = new(StringComparer.Ordinal);
    private FrozenDictionary<string, FenceEntry> _entries = FrozenDictionary<string, FenceEntry>.Empty;

    public OwnershipFence(TransferStore store, DocumentEngine engine, RealtimeAdmission admission, TimeProvider time, ILogger<OwnershipFence> logger)
    {
        _admission = admission;
        _store = store;
        _time = time;
        _logger = logger;
        _local = engine.AddLocalCommitListener(Changed);
        _remote = engine.AddRemoteApplyListener(Changed);
    }

    int IServerInitializer.Order => 20;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await ReloadAsync(cancellationToken) switch
        {
            null => new StartupReady(),
            { } failure => new StartupFailed("Ownership fence", failure.Message),
        };

    public override void Dispose()
    {
        _local.Dispose();
        _remote.Dispose();
        _reload.Dispose();
        base.Dispose();
    }

    private void Changed(CommittedOpBatch batch)
    {
        if (batch.DatabaseKey == SystemStore.SystemDb && batch.Entries.Any(static entry => entry.Collection == TransferStore.Collection))
        {
            _dirty.Set();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _dirty.WaitForSignalAsync(stoppingToken))
            {
                _dirty.TryConsume();
                if (await ReloadAsync(stoppingToken) is { } failure)
                {
                    LogReloadFailed(_logger, failure.Message);
                    await Task.Delay(TimeSpan.FromSeconds(1), _time, stoppingToken);
                    _dirty.Set();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask<SystemStorageError?> ReloadAsync(CancellationToken cancellationToken)
    {
        await _reload.WaitAsync(cancellationToken);
        try
        {
            var open = await _store.ListOpenAsync(cancellationToken);
            if (open is SystemStorageError failure)
            {
                return failure;
            }

            var items = open is IReadOnlyList<ProjectTransfer> list ? list : [];
            var next = new Dictionary<string, FenceEntry>(StringComparer.Ordinal);
            foreach (var transfer in items)
            {
                if (transfer is { IsFencing: true, FenceStart: { } start })
                {
                    next[transfer.ProjectId] = new FenceEntry(transfer.Id, transfer.ProjectId, transfer.FromUserId, transfer.Version, transfer.State, start, transfer.Kind);
                }
                else if (transfer is { Kind: TransferKinds.Admin, IsOpen: true })
                {
                    next[transfer.ProjectId] = new FenceEntry(transfer.Id, transfer.ProjectId, transfer.FromUserId, transfer.Version, transfer.State, transfer.CreatedAt, transfer.Kind);
                }
            }

            lock (_gate)
            {
                _entries = next.ToFrozenDictionary(StringComparer.Ordinal);
                foreach (var stale in _confirmed.Keys.Where(id => !next.Values.Any(entry => entry.TransferId == id && entry.Version == _confirmed[id])).ToArray())
                {
                    _confirmed.Remove(stale);
                }
            }

            return null;
        }
        finally
        {
            _reload.Release();
        }
    }

    public FenceEntry? Active(string projectId)
    {
        var entries = Volatile.Read(ref _entries);
        if (entries.Count == 0 || !entries.TryGetValue(projectId, out var entry))
        {
            return null;
        }

        if (_time.GetUtcNow() >= entry.FenceStart)
        {
            return entry;
        }

        lock (_gate)
        {
            return _confirmed.TryGetValue(entry.TransferId, out var version) && version == entry.Version ? entry : null;
        }
    }

    public FenceEntry? Pending(string projectId)
    {
        var entries = Volatile.Read(ref _entries);
        return entries.Count > 0 && entries.TryGetValue(projectId, out var entry) ? entry : null;
    }

    public AccessDenied? Refuse(string projectId, string? userId, ProjectRole required, ApiKeyScopes keyScope, string method, string? requestId)
    {
        if (Active(projectId) is not { } entry)
        {
            return null;
        }

        var previousOwner = string.Equals(userId, entry.FromUserId, StringComparison.Ordinal);
        var reading = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);
        if (reading && !(previousOwner && !entry.SupportHold))
        {
            return null;
        }

        var refused = previousOwner
            || required >= ProjectRole.Admin
            || (keyScope & ControlScopes) != ApiKeyScopes.None;
        return refused
            ? new AccessDenied(StatusCodes.Status409Conflict, new ApiError(
                SwitchingCode,
                entry.SupportHold ? SupportHoldMessage : "This project is moving to a new owner right now. Changes to its keys, members and settings wait until the switch is done. Try again in a minute.",
                requestId))
            : null;
    }

    private const ApiKeyScopes ControlScopes = ApiKeyScopes.WebhooksManage | ApiKeyScopes.AuthClientsManage | ApiKeyScopes.DbAdmin
        | ApiKeyScopes.FilesAdmin | ApiKeyScopes.TenancyManage | ApiKeyScopes.AppsDeploy | ApiKeyScopes.Backups;

    public FenceReply Probe(FenceRequest request, string capability)
    {
        ArgumentNullException.ThrowIfNull(request);
        var entries = Volatile.Read(ref _entries);
        var entry = entries.Values.FirstOrDefault(candidate => candidate.TransferId == request.TransferId);
        if (entry is null || entry.Version != request.Version)
        {
            return new FenceReply(false, false, capability, entry?.Version ?? 0, entry?.State);
        }

        if (request.Confirm)
        {
            bool first;
            lock (_gate)
            {
                first = !_confirmed.TryGetValue(entry.TransferId, out var seen) || seen != entry.Version;
                _confirmed[entry.TransferId] = entry.Version;
            }

            if (first && !entry.SupportHold)
            {
                _admission.RecheckUser(entry.FromUserId);
            }
        }

        return new FenceReply(true, request.Confirm || _time.GetUtcNow() >= entry.FenceStart, capability, entry.Version, entry.State);
    }

    [LoggerMessage(EventId = 8321, Level = LogLevel.Warning, Message = "Ownership fence could not reload open transfers: {Reason}")]
    private static partial void LogReloadFailed(ILogger logger, string reason);
}
