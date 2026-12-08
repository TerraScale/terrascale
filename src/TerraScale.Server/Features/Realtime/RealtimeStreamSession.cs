using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public sealed record RealtimeStreamScope(string? DatabaseKey, string? Collection, RealtimeStreamFilter Filter, long? MaxEventBytes = null);

public sealed class RealtimeStreamSession(
    DocumentEngine engine,
    ChangeStreamHub hub,
    RealtimeSubscription subscription,
    RealtimeStreamScope scope,
    RealtimeCursor? cursor,
    Func<CancellationToken, ValueTask<bool>> reauthorize,
    TimeProvider timeProvider)
{
    private static readonly TimeSpan TerminalFlushTimeout = TimeSpan.FromSeconds(2);

    private readonly HashSet<long> _caughtUp = [];
    private string? _lastEventId;
    private long _epoch;

    public async Task RunAsync(SseClient sse, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sse);
        using var owned = subscription;
        using var background = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = HeartbeatAsync(sse, background.Token);
        var reauth = ReauthorizeLoopAsync(background.Token);
        try
        {
            await sse.CommentAsync("subscribed", cancellationToken);
            _epoch = await ReadEpochAsync(cancellationToken);
            var liveCursor = long.MinValue;
            if (cursor is { } resume && scope.DatabaseKey is { } databaseKey)
            {
                if (!await CatchUpAsync(sse, databaseKey, resume, cancellationToken))
                {
                    return;
                }

                liveCursor = resume.AfterSeq;
            }

            await DrainLiveAsync(sse, liveCursor, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }
        finally
        {
            await background.CancelAsync();
            await heartbeat;
            await reauth;
        }
    }

    private async ValueTask<long> ReadEpochAsync(CancellationToken cancellationToken)
    {
        if (scope.DatabaseKey is not { } databaseKey)
        {
            return 0;
        }

        var read = await engine.GetRestoreEpochAsync(databaseKey, cancellationToken);
        return read switch
        {
            long epoch => epoch,
            StorageFailure => 0,
        };
    }

    private async ValueTask<bool> CatchUpAsync(SseClient sse, string databaseKey, RealtimeCursor resume, CancellationToken cancellationToken)
    {
        if (!resume.Explicit && !string.Equals(resume.NodeId, hub.NodeId, StringComparison.Ordinal))
        {
            return await OverflowAsync(sse, "catchup_unavailable", cancellationToken);
        }

        if (!resume.Explicit && resume.RestoreEpoch != _epoch)
        {
            return await OverflowAsync(sse, "restore_epoch_changed", cancellationToken);
        }

        var summary = await engine.GetReplicationSummaryAsync(databaseKey, cancellationToken);
        if (summary is DatabaseReplicationSummary current && resume.AfterSeq > current.LastSeq)
        {
            return await OverflowAsync(sse, "restore_epoch_changed", cancellationToken);
        }

        var limit = hub.Config.MaxCatchup;
        var probe = limit < int.MaxValue ? limit + 1 : limit;
        var read = await engine.ReadChangeFeedSinceAsync(databaseKey, scope.Collection, resume.AfterSeq, probe, cancellationToken);
        return read switch
        {
            ChangeFeedPage page when page.CompactedThrough > resume.AfterSeq => await OverflowAsync(sse, "catchup_unavailable", cancellationToken),
            ChangeFeedPage page => await ReplayAsync(sse, databaseKey, page.Entries, limit, cancellationToken),
            StorageFailure => await OverflowAsync(sse, "catchup_unavailable", cancellationToken),
        };
    }

    private async ValueTask<bool> ReplayAsync(SseClient sse, string databaseKey, IReadOnlyList<OpLogEntry> entries, int limit, CancellationToken cancellationToken)
    {
        var count = Math.Min(entries.Count, limit);
        for (var i = 0; i < count; i++)
        {
            var entry = entries[i];
            if (hub.ToSerializedPayload(databaseKey, entry, includeDocument: true) is { } payload && scope.Filter.Matches(payload))
            {
                await SendAsync(sse, payload, cancellationToken);
            }

            _caughtUp.Add(entry.Seq);
            _lastEventId = FormatId(entry.Seq, entry.Hlc);
        }

        return entries.Count <= limit || await OverflowAsync(sse, "catchup_limit", cancellationToken);
    }

    private async ValueTask<bool> OverflowAsync(SseClient sse, string reason, CancellationToken cancellationToken)
    {
        await SendOverflowAsync(sse, reason, cancellationToken);
        return false;
    }

    private async ValueTask DrainLiveAsync(SseClient sse, long liveCursor, CancellationToken cancellationToken)
    {
        var reader = subscription.Reader;
        while (!subscription.Overflowed && await reader.WaitToReadAsync(cancellationToken))
        {
            while (!subscription.Overflowed && reader.TryRead(out var payload))
            {
                if (payload.Seq <= liveCursor || (_caughtUp.Count > 0 && _caughtUp.Contains(payload.Seq)) || !scope.Filter.Matches(payload))
                {
                    continue;
                }

                await SendAsync(sse, payload, cancellationToken);
            }
        }

        if (subscription.Termination is { } termination)
        {
            var json = JsonSerializer.Serialize(new RealtimeTerminationPayload(termination.Reason, _lastEventId), ServerJson.Options);
            TimeSpan? retry = string.Equals(termination.EventType, RealtimeEventTypes.Shutdown, StringComparison.Ordinal) ? hub.Config.ShutdownRetry : null;
            using var flushDeadline = new CancellationTokenSource(TerminalFlushTimeout, timeProvider);
            using var flush = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, flushDeadline.Token);
            try
            {
                await sse.SendEventAsync(termination.EventType, [json], retry: retry, cancellationToken: flush.Token);
            }
            catch (OperationCanceledException) when (flushDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return;
            }

            return;
        }

        if (subscription.Overflowed)
        {
            await SendOverflowAsync(sse, "buffer_full", cancellationToken);
        }
    }

    private string FormatId(long seq, long hlc) => RealtimeChangePayload.FormatEventId(hub.NodeId, _epoch, seq, hlc);

    private async ValueTask SendAsync(SseClient sse, RealtimeChangePayload payload, CancellationToken cancellationToken)
    {
        var eventId = FormatId(payload.Seq, payload.Hlc);
        var utf8 = payload.SerializedUtf8.IsEmpty
            ? JsonSerializer.SerializeToUtf8Bytes(payload, ServerJson.Options)
            : payload.SerializedUtf8;
        if (scope.MaxEventBytes is { } limit && EventBytes(payload.EventType, eventId, utf8.Length) + sse.PendingRetryBytes > limit)
        {
            utf8 = JsonSerializer.SerializeToUtf8Bytes(
                payload with { Document = null, DocumentOmitted = RealtimeEndpointSupport.DocumentOmittedTooLarge },
                ServerJson.Options);
        }

        await sse.SendEventUtf8Async(payload.EventType, utf8, eventId, cancellationToken: cancellationToken);
        _lastEventId = eventId;
    }

    private static long EventBytes(string eventType, string eventId, int utf8Bytes) =>
        7 + Encoding.UTF8.GetByteCount(eventType) + 1 + 4 + Encoding.UTF8.GetByteCount(eventId) + 1 + 6 + utf8Bytes + 2;

    private async ValueTask SendOverflowAsync(SseClient sse, string reason, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new RealtimeOverflowPayload(reason, _lastEventId), ServerJson.Options);
        await sse.SendEventAsync(RealtimeEventTypes.Overflow, [json], cancellationToken: cancellationToken);
    }

    private async Task ReauthorizeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(hub.Config.ReauthorizeInterval, timeProvider);
            var requests = subscription.ReauthorizeRequests;
            Task<bool>? tick = null;
            Task<bool>? requested = null;
            while (!subscription.IsDisposed)
            {
                tick ??= timer.WaitForNextTickAsync(cancellationToken).AsTask();
                requested ??= requests.WaitToReadAsync(cancellationToken).AsTask();
                var completed = await Task.WhenAny(tick, requested);
                cancellationToken.ThrowIfCancellationRequested();
                if (ReferenceEquals(completed, tick))
                {
                    tick = null;
                }
                else
                {
                    requested = null;
                    while (requests.TryRead(out _))
                    {
                    }
                }

                if (!await reauthorize(cancellationToken))
                {
                    subscription.Terminate(RealtimeEventTypes.Revoked, "credentials_revoked");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }

    private async Task HeartbeatAsync(SseClient sse, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(hub.Config.HeartbeatInterval, timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await sse.CommentAsync("heartbeat", cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }
    }
}
