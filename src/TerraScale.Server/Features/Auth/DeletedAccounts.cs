using System.Collections.Concurrent;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct ScanDeletedAccounts;

public readonly record struct EraseDeletedAccount(string UserId);

public readonly union DeletedAccountSweep(ScanDeletedAccounts, EraseDeletedAccount);

public sealed partial class DeletedAccounts : IServerInitializer, IDisposable
{
    private readonly SystemStore _systemStore;
    private readonly AuthLedger _ledger;
    private readonly ILogger<DeletedAccounts> _logger;
    private readonly ConcurrentDictionary<string, byte> _deleted = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<DeletedAccountSweep> _sweeps = Channel.CreateUnbounded<DeletedAccountSweep>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IDisposable[] _subscriptions;

    public DeletedAccounts(DocumentEngine engine, SystemStore systemStore, AuthLedger ledger, ILogger<DeletedAccounts> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _systemStore = systemStore;
        _ledger = ledger;
        _logger = logger;
        _subscriptions =
        [
            engine.AddLocalCommitListener(OnCommitted),
            engine.AddRemoteApplyListener(OnCommitted),
        ];
    }

    int IServerInitializer.Order => 6;

    public IAsyncEnumerable<DeletedAccountSweep> ReadSweepsAsync(CancellationToken cancellationToken) =>
        _sweeps.Reader.ReadAllAsync(cancellationToken);

    public ValueTask WhenLoadedAsync(CancellationToken cancellationToken) =>
        _loaded.Task.IsCompletedSuccessfully ? ValueTask.CompletedTask : new ValueTask(_loaded.Task.WaitAsync(cancellationToken));

    public bool IsDeleted(string userId) => _deleted.ContainsKey(userId);

    public void Sweep(DeletedAccountSweep sweep) => _sweeps.Writer.TryWrite(sweep);

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        var loaded = await _ledger.DeletedUserIdsAsync(cancellationToken);
        return loaded switch
        {
            IReadOnlyList<string> ids => Loaded(ids),
            SystemStorageError failure => new StartupFailed(nameof(DeletedAccounts), failure.Message),
        };
    }

    private StartupReady Loaded(IReadOnlyList<string> ids)
    {
        foreach (var id in ids)
        {
            _deleted.TryAdd(id, 0);
        }

        _loaded.TrySetResult();
        Sweep(new ScanDeletedAccounts());
        return new StartupReady();
    }

    public ValueTask<SystemStore.ExistingUserIdsOutcome> ResurrectedAsync(CancellationToken cancellationToken) =>
        _systemStore.DeletedAccountsNeedingErasureAsync([.. _deleted.Keys], cancellationToken);

    public async ValueTask<DeletedAccountEraseOutcome> EraseAsync(string userId, CancellationToken cancellationToken)
    {
        var erased = await _systemStore.EraseDeletedAccountAsync(userId, cancellationToken);
        return erased switch
        {
            bool removed when removed => RecordErased(userId),
            bool => false,
            SystemStorageError failure => failure,
        };
    }

    private bool RecordErased(string userId)
    {
        LogErased(_logger, userId);
        return true;
    }

    public async ValueTask<DeletedAccountEraseOutcome> ReclaimEmailAsync(string? email, CancellationToken cancellationToken)
    {
        if (email is null)
        {
            return false;
        }

        var holder = await _systemStore.FindUserByEmailAsync(email, cancellationToken);
        return holder switch
        {
            UserInfo user => await EraseAsync(user.Id, cancellationToken),
            UserNotFound => false,
            SystemStorageError s => s,
        };
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _sweeps.Writer.TryComplete();
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, PlatformStorage.AuthDb, StringComparison.Ordinal))
        {
            return;
        }

        var projectRemoved = false;
        foreach (var entry in batch.Entries)
        {
            if (entry.DocId is not { Length: > 0 } docId)
            {
                continue;
            }

            if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
            {
                if (!PlatformStorage.IsSplit && string.Equals(entry.Collection, SystemStore.ProjectsCol, StringComparison.Ordinal))
                {
                    projectRemoved = true;
                }

                continue;
            }

            switch (entry.Collection)
            {
                case AuthLedger.Collection when AuthLedger.DeletedUserId(docId) is { } userId:
                    _deleted.TryAdd(userId, 0);
                    Sweep(new EraseDeletedAccount(userId));
                    break;
                case SystemStore.UsersCol when _deleted.ContainsKey(docId):
                    Sweep(new EraseDeletedAccount(docId));
                    break;
            }
        }

        if (projectRemoved && !_deleted.IsEmpty)
        {
            Sweep(new ScanDeletedAccounts());
        }
    }

    [LoggerMessage(EventId = 7341, Level = LogLevel.Warning, Message = "Removed the user row of deleted account {UserId} again, with its sessions, memberships, owned projects and their keys: a later write from another node had brought it back")]
    private static partial void LogErased(ILogger logger, string userId);
}
