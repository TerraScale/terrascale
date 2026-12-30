using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public sealed class DatabaseUses(SystemStore systemStore, Func<string, bool> hasData, TimeProvider timeProvider) : IDisposable
{
    public static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(2);

    private const int Attempts = 5;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly ConcurrentDictionary<long, Task> _waiting = new();
    private readonly CancellationTokenSource _ended = new();
    private long _lastId;

    public void NoteCommit(CommittedOpBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (SystemStore.IsFirstWrite(batch))
        {
            Note(batch.DatabaseKey, unlessUnrecorded: false);
        }
    }

    public void NoteOpened(DatabaseOpenedEvent opened)
    {
        ArgumentNullException.ThrowIfNull(opened);
        NoteHeld(opened.DatabaseKey);
    }

    public void NoteHeld(string databaseKey)
    {
        if (hasData(databaseKey))
        {
            Note(databaseKey, unlessUnrecorded: true);
        }
    }

    public async Task SettleAsync()
    {
        try
        {
            await Task.WhenAll(_waiting.Values).WaitAsync(SettleLimit, timeProvider);
        }
        catch (TimeoutException)
        {
        }

        await _ended.CancelAsync();
    }

    public void Dispose() => _ended.Dispose();

    private void Note(string databaseKey, bool unlessUnrecorded)
    {
        if (_ended.IsCancellationRequested || !TieredStorageService.TryParseDatabaseKey(databaseKey, out var projectId, out var databaseName))
        {
            return;
        }

        var recording = RecordAsync(databaseKey, projectId, databaseName, unlessUnrecorded, _ended.Token);
        if (recording.IsCompleted)
        {
            return;
        }

        var id = Interlocked.Increment(ref _lastId);
        _waiting[id] = recording;
        _ = recording.ContinueWith(_ => _waiting.TryRemove(id, out Task? _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RecordAsync(string databaseKey, string projectId, string databaseName, bool unlessUnrecorded, CancellationToken cancellationToken)
    {
        try
        {
            var known = await systemStore.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken);
            if (known is DatabaseInfo { Use: DatabaseUse.Used } || (unlessUnrecorded && known is DatabaseInfo { Use: null }))
            {
                return;
            }

            await Task.Yield();
            for (var attempt = 1; attempt <= Attempts; attempt++)
            {
                if (!hasData(databaseKey) || await systemStore.RecordUseAsync(projectId, databaseName, cancellationToken))
                {
                    return;
                }

                await Task.Delay(RetryDelay * attempt, timeProvider, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
