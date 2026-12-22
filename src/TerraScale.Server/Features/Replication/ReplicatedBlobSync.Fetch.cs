using System.Collections.Concurrent;
using TerraScale.Server.Features.Files.Catalog;

namespace TerraScale.Server.Features.Replication;

public readonly record struct BlobFetched;

public readonly record struct BlobFetchPending(int RetryAfterSeconds);

public readonly record struct BlobFetchFailed(string Reason);

public readonly union BlobFetchOutcome(BlobFetched, BlobFetchPending, BlobFetchFailed);

public sealed partial class ReplicatedBlobSync
{
    private const int MaxConcurrentFetches = 4;
    private const int MaxPendingFetches = 64;
    private const int FetchDrainBatch = 32;
    private const int FetchRetryAfterSeconds = 5;
    private static readonly TimeSpan ReadFetchWait = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _blobFetches = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _fetchSlots = new(MaxConcurrentFetches, MaxConcurrentFetches);
    private int _draining;

    public async ValueTask<bool> HealMissingBlobsAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _draining, 1) != 0)
        {
            return true;
        }

        try
        {
            var listed = await fileCatalog.ListDueJobsAsync(StorageJobKind.FetchBlob, FetchDrainBatch, cancellationToken);
            var jobs = listed switch
            {
                IReadOnlyList<StorageJobRecord> items => items,
                FileCatalogStorageError failure => LogDrainFailure(failure.Message),
            };
            if (jobs is null)
            {
                return false;
            }

            var runs = new Task<bool>[jobs.Count];
            for (var i = 0; i < jobs.Count; i++)
            {
                runs[i] = RunFetchJobAsync(jobs[i], cancellationToken).AsTask();
            }

            var results = await Task.WhenAll(runs);
            return jobs.Count < FetchDrainBatch && Array.TrueForAll(results, static done => done);
        }
        finally
        {
            Volatile.Write(ref _draining, 0);
        }
    }

    public async ValueTask<BlobFetchOutcome> FetchForReadAsync(FileObjectRecord item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (discovery.GetPeers().Count == 0)
        {
            return new BlobFetchFailed($"The bytes of object '{item.Key}' are missing and no peer is configured to hold a copy.");
        }

        var queued = await fileCatalog.EnsureFetchJobAsync(item.BlobId, item.StorageKey, cancellationToken);
        if (queued is FileCatalogStorageError queueError)
        {
            return new BlobFetchFailed(queueError.Message);
        }

        var fetch = StartFetch(item);
        if (fetch is null)
        {
            return new BlobFetchPending(FetchRetryAfterSeconds);
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(ReadFetchWait, timeProvider, wait.Token);
        var first = await Task.WhenAny(fetch, delay);
        await wait.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return first == fetch && await fetch
            ? new BlobFetched()
            : new BlobFetchPending(FetchRetryAfterSeconds);
    }

    private async ValueTask<bool> RunFetchJobAsync(StorageJobRecord job, CancellationToken cancellationToken)
    {
        var lookup = await fileCatalog.GetObjectByBlobAsync(job.Payload ?? string.Empty, cancellationToken);
        return lookup switch
        {
            FileObjectRecord item => await FetchJobItemAsync(job, item, cancellationToken),
            FileCatalogNotFound => await CompleteFetchJobAsync(job, cancellationToken),
            FileCatalogStorageError failure => LogFetchFailure(job.TargetKey, failure.Message),
        };
    }

    private async ValueTask<bool> FetchJobItemAsync(StorageJobRecord job, FileObjectRecord item, CancellationToken cancellationToken)
    {
        var fetch = StartFetch(item);
        if (fetch is null)
        {
            return false;
        }

        if (await fetch)
        {
            return true;
        }

        var rescheduled = await fileCatalog.RescheduleJobAsync(job, "No reachable peer returned the blob, or background uploads are held.", cancellationToken);
        return rescheduled switch
        {
            bool => true,
            FileCatalogStorageError failure => LogFetchFailure(item.Key, failure.Message),
        };
    }

    private async ValueTask<bool> CompleteFetchJobAsync(StorageJobRecord job, CancellationToken cancellationToken)
    {
        var completed = await fileCatalog.CompleteJobAsync(job.JobId, cancellationToken);
        return completed switch
        {
            bool => true,
            FileCatalogStorageError failure => LogFetchFailure(job.TargetKey, failure.Message),
        };
    }

    private Task<bool>? StartFetch(FileObjectRecord item)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        if (_blobFetches.TryGetValue(item.BlobId, out var running))
        {
            return running.Value;
        }

        if (_blobFetches.Count >= MaxPendingFetches)
        {
            return null;
        }

        var shutdown = _shutdown.Token;
        return _blobFetches.GetOrAdd(item.BlobId, _ => new Lazy<Task<bool>>(() => FetchBlobOnceAsync(item, shutdown))).Value;
    }

    private async Task<bool> FetchBlobOnceAsync(FileObjectRecord item, CancellationToken shutdown)
    {
        try
        {
            await _fetchSlots.WaitAsync(shutdown);
            try
            {
                var present = await files.BlobExistsLocallyOrRemotelyAsync(item.StorageKey, shutdown)
                    || await DownloadFromPeersAsync(item, preferredNodes: null, shutdown);
                if (!present)
                {
                    return false;
                }

                var completed = await fileCatalog.CompleteFetchAsync(item.BlobId, item.StorageKey, shutdown);
                return completed switch
                {
                    bool => true,
                    FileCatalogStorageError failure => LogFetchFailure(item.Key, failure.Message),
                };
            }
            finally
            {
                _fetchSlots.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _blobFetches.TryRemove(item.BlobId, out _);
        }
    }

    private IReadOnlyList<StorageJobRecord>? LogDrainFailure(string reason)
    {
        LogFetchFailed(logger, "fetch queue", reason);
        return null;
    }

    private bool LogFetchFailure(string target, string reason)
    {
        LogFetchFailed(logger, target, reason);
        return false;
    }

    [LoggerMessage(EventId = 7138, Level = LogLevel.Warning, Message = "Fetching replicated bytes for {Target} failed: {Reason}")]
    private static partial void LogFetchFailed(ILogger logger, string target, string reason);
}
