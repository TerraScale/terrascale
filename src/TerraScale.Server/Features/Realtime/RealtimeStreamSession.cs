using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Live;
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
    TimeProvider timeProvider,
    LiveUsageCounter? usage = null)
{
    private static readonly TimeSpan TerminalFlushTimeout = TimeSpan.FromSeconds(2);

    private readonly HashSet<long> _caughtUp = [];
    private string? _lastEventId;
    private long _epoch;

    public async Task RunAsync(SseClient sse, CancellationToken requestAborted)
    {
        ArgumentNullException.ThrowIfNull(sse);
        using var owned = subscription;
        using var background = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        var cancellationToken = background.Token;
        var heartbeat = HeartbeatAsync(sse, background);
        var reauth = ReauthorizeLoopAsync(cancellationToken);
        try
        {
            if (!await SendCommentAsync(sse, "subscribed", cancellationToken))
            {
                return;
            }

            if (!subscription.IsClosed && scope.DatabaseKey is { } databaseKey)
            {
                var read = await engine.GetRestoreEpochAsync(databaseKey, cancellationToken);
                var epoch = read switch
                {
                    long value => (long?)value,
                    StorageFailure => null,
                };
                if (epoch is { } current)
                {
                    _epoch = current;
                    if (!subscription.IsClosed && cursor is { } resume)
                    {
                        await CatchUpAsync(sse, databaseKey, resume, cancellationToken);
                    }
                }
                else
                {
                    subscription.Terminate(RealtimeEventTypes.Overflow, "catchup_unavailable");
                }
            }

            await DrainLiveAsync(sse, cursor?.AfterSeq ?? long.MinValue, cancellationToken);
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
            await IgnoreAsync(heartbeat);
            await IgnoreAsync(reauth);
        }
    }

    private static async Task IgnoreAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
        }
    }

    private async ValueTask CatchUpAsync(SseClient sse, string databaseKey, RealtimeCursor resume, CancellationToken cancellationToken)
    {
        if (!resume.Explicit && !string.Equals(resume.NodeId, hub.NodeId, StringComparison.Ordinal))
        {
            subscription.Terminate(RealtimeEventTypes.Overflow, "catchup_unavailable");
            return;
        }

        if (!resume.Explicit && resume.RestoreEpoch != _epoch)
        {
            subscription.Terminate(RealtimeEventTypes.Overflow, "restore_epoch_changed");
            return;
        }

        var limit = hub.Config.MaxCatchup;
        var probe = limit < int.MaxValue ? limit + 1 : limit;
        var read = await engine.ReadChangeFeedSinceAsync(databaseKey, scope.Collection, resume.AfterSeq, probe, cancellationToken);
        var page = read switch
        {
            ChangeFeedPage result => result,
            StorageFailure => null,
        };
        if (page is null || page.CompactedThrough > resume.AfterSeq)
        {
            subscription.Terminate(RealtimeEventTypes.Overflow, "catchup_unavailable");
            return;
        }

        if (resume.AfterSeq > page.LastSeq)
        {
            subscription.Terminate(RealtimeEventTypes.Overflow, "restore_epoch_changed");
            return;
        }

        var entries = page.Entries;
        var count = Math.Min(entries.Count, limit);
        for (var i = 0; i < count && !subscription.IsClosed; i++)
        {
            var entry = entries[i];
            if (hub.ToSerializedPayload(databaseKey, entry, includeDocument: true) is { } payload && scope.Filter.Matches(payload))
            {
                if (!await SendAsync(sse, payload, cancellationToken))
                {
                    return;
                }
            }
            else
            {
                _lastEventId = FormatId(entry.Seq, entry.Hlc);
            }

            _caughtUp.Add(entry.Seq);
        }

        if (entries.Count > limit && !subscription.IsClosed)
        {
            subscription.Terminate(RealtimeEventTypes.Overflow, "catchup_limit");
        }
    }

    private async ValueTask DrainLiveAsync(SseClient sse, long liveCursor, CancellationToken cancellationToken)
    {
        while (!subscription.IsClosed && await subscription.WaitForChangesAsync(cancellationToken))
        {
            while (subscription.TryReadChange(out var payload) && !subscription.IsClosed)
            {
                if (payload.Seq <= liveCursor || (_caughtUp.Count > 0 && _caughtUp.Contains(payload.Seq)) || !scope.Filter.Matches(payload))
                {
                    continue;
                }

                if (!await SendAsync(sse, payload, cancellationToken))
                {
                    return;
                }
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
                if (!sse.IsClosed) { usage?.AddFrame(); }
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

    private async ValueTask<bool> SendAsync(SseClient sse, RealtimeChangePayload payload, CancellationToken cancellationToken)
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

        if (subscription.IsClosed)
        {
            return false;
        }

        using var deadline = new CancellationTokenSource(hub.Config.SlowClientFlushTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await sse.SendEventUtf8Async(payload.EventType, utf8, eventId, cancellationToken: linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            subscription.Close();
            return false;
        }

        if (sse.IsClosed)
        {
            subscription.Close();
            return false;
        }

        usage?.AddFrame();
        _lastEventId = eventId;
        return true;
    }

    private async ValueTask<bool> SendCommentAsync(SseClient sse, string comment, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(hub.Config.SlowClientFlushTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await sse.CommentAsync(comment, linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            subscription.Close();
            return false;
        }

        if (sse.IsClosed)
        {
            subscription.Close();
            return false;
        }

        return true;
    }

    private static long EventBytes(string eventType, string eventId, int utf8Bytes) =>
        7 + Encoding.UTF8.GetByteCount(eventType) + 1 + 4 + Encoding.UTF8.GetByteCount(eventId) + 1 + 6 + utf8Bytes + 2;

    private async ValueTask SendOverflowAsync(SseClient sse, string reason, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new RealtimeOverflowPayload(reason, _lastEventId), ServerJson.Options);
        using var deadline = new CancellationTokenSource(hub.Config.SlowClientFlushTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await sse.SendEventAsync(RealtimeEventTypes.Overflow, [json], cancellationToken: linked.Token);
            if (!sse.IsClosed) { usage?.AddFrame(); }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            subscription.Close();
        }
    }

    private async Task ReauthorizeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(hub.Config.ReauthorizeInterval, timeProvider);
            Task<bool>? tick = null;
            Task<bool>? requested = null;
            while (!subscription.IsClosed)
            {
                tick ??= timer.WaitForNextTickAsync(cancellationToken).AsTask();
                requested ??= subscription.WaitForReauthorizationRequestAsync(cancellationToken).AsTask();
                var completed = await Task.WhenAny(tick, requested);
                cancellationToken.ThrowIfCancellationRequested();
                if (ReferenceEquals(completed, tick))
                {
                    tick = null;
                }
                else
                {
                    requested = null;
                    subscription.DrainReauthorizationRequests();
                }

                if (subscription.IsClosed || !await completed)
                {
                    return;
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
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            subscription.Terminate(RealtimeEventTypes.Revoked, "reauthorization_failed");
        }
    }

    private async Task HeartbeatAsync(SseClient sse, CancellationTokenSource background)
    {
        var cancellationToken = background.Token;
        try
        {
            using var timer = new PeriodicTimer(hub.Config.HeartbeatInterval, timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!await SendCommentAsync(sse, "heartbeat", cancellationToken))
                {
                    await background.CancelAsync();
                    return;
                }

                usage?.Flush();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
            await background.CancelAsync();
        }
    }
}
