using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Auth;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Infrastructure;

public sealed class ServerPlatformLoginPageCache(DocumentEngine engine, PlatformLoginPage loginPage) : IServerInitializer, IDisposable
{
    private IDisposable? _localCommitSub;
    private IDisposable? _remoteApplySub;
    private IDisposable? _restoredSub;
    private IDisposable? _deletedSub;

    int IServerInitializer.Order => 3;

    ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        _localCommitSub ??= engine.AddLocalCommitListener(OnCommit);
        _remoteApplySub ??= engine.AddRemoteApplyListener(OnCommit);
        _restoredSub ??= engine.AddDatabaseRestoredListener(OnRestored);
        _deletedSub ??= engine.AddDatabaseDeletedListener(OnDeleted);
        return ValueTask.FromResult<StartupOutcome>(new StartupReady());
    }

    public void Dispose()
    {
        _localCommitSub?.Dispose();
        _remoteApplySub?.Dispose();
        _restoredSub?.Dispose();
        _deletedSub?.Dispose();
    }

    private void OnCommit(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return;
        }

        if (batch.SeqsChangingOtherRows.Count > 0)
        {
            loginPage.Invalidate();
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            if (string.Equals(batch.Entries[i].Collection, AuthPageStore.Collection, StringComparison.Ordinal))
            {
                loginPage.Invalidate();
                return;
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            loginPage.Invalidate();
        }
    }

    private void OnDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        if (string.Equals(deleted.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            loginPage.Invalidate();
        }
    }
}
