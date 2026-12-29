using System.Globalization;
using System.Text.Json;

namespace TerraScale;

internal sealed record LivePlan(int Generation, IReadOnlyList<LiveRequestEntry> Entries, IReadOnlyList<LiveQueryCore> Cores);

internal sealed record LiveQuerySetChanged;

internal sealed record LiveReconnect(LiveError Error, int? RetryAfterSeconds);

internal sealed record LiveShutdown(string Reason, int? RetryMilliseconds);

internal sealed record LiveIntegrityReset(string Message);

internal sealed record LiveRejected(LiveError Error);

internal sealed record LiveTerminated(LiveError Error);

internal sealed record LiveStopped;

internal readonly union LiveStop(LiveQuerySetChanged, LiveReconnect, LiveShutdown, LiveIntegrityReset, LiveRejected, LiveTerminated, LiveStopped);

public sealed partial class LiveClient
{
    private const string StreamInterrupted = "live_stream_interrupted";

    private int _attempt;

    private bool _oversized;

    private bool _applied;

    private LiveWire.AggregateReuser? _reuseAggregate;

    private LiveQueryCore[]? _cachedCores;

    private int _cachedCoresGeneration = -1;

    public void Reconnect()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
            if (_terminated)
            {
                return;
            }
            _generation++;
        }
        ScheduleReopen();
    }

    private async Task RunAsync()
    {
        try
        {
            await LoopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (!_disposedToken.IsCancellationRequested)
        {
            Terminate(new LiveError(LiveErrorCodes.SessionFailed, $"The live session stopped after an internal failure: {Describe(ex)}", Retryable: false));
        }
        catch (Exception) when (_disposedToken.IsCancellationRequested)
        {
        }
    }

    private async Task LoopAsync()
    {
        var hold = -1;
        while (!_disposedToken.IsCancellationRequested)
        {
            if (await NextPlanAsync(hold).ConfigureAwait(false) is not { } plan)
            {
                return;
            }
            hold = -1;
            LiveStop stop;
            try
            {
                stop = await ConnectAsync(plan).ConfigureAwait(false);
            }
            catch (Exception ex) when (!_disposedToken.IsCancellationRequested)
            {
                stop = StreamFault(ex);
            }
            var decision = stop switch
            {
                LiveQuerySetChanged => LiveDecision.Immediately,
                LiveIntegrityReset => LiveDecision.Immediately,
                LiveReconnect reconnect => Reconnect(reconnect, plan),
                LiveShutdown shutdown => Shutdown(shutdown),
                LiveRejected rejected => Reject(rejected.Error, plan),
                LiveTerminated terminated => Terminate(terminated.Error),
                LiveStopped => LiveDecision.Exit,
            };
            if (decision.Stop)
            {
                return;
            }
            hold = decision.HoldGeneration ?? hold;
            if (decision.Delay is { } delay && !await DelayAsync(delay).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    private async Task<LivePlan?> NextPlanAsync(int hold)
    {
        while (true)
        {
            Task wake;
            List<LiveQueryCore> cores;
            int generation;
            lock (_gate)
            {
                if (_disposedToken.IsCancellationRequested || _terminated)
                {
                    return null;
                }
                wake = _wake.Task;
                generation = _generation;
                var ready = _settledGeneration == _generation && _generation != hold;
                cores = ready ? [.. _queries] : [];
            }
            if (cores.Count > 0)
            {
                var entries = new List<LiveRequestEntry>(cores.Count);
                var included = new List<LiveQueryCore>(cores.Count);
                foreach (var core in cores)
                {
                    if (core.CaptureEntry() is { } entry)
                    {
                        entries.Add(entry);
                        included.Add(core);
                    }
                }
                if (entries.Count > 0)
                {
                    return new LivePlan(generation, entries, included);
                }
                hold = generation;
                continue;
            }
            await wake.ConfigureAwait(false);
        }
    }

    private async Task<LiveStop> ConnectAsync(LivePlan plan)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(_disposedToken);
        lock (_gate)
        {
            if (_generation != plan.Generation)
            {
                return new LiveQuerySetChanged();
            }
            _connection = connection;
            _connectionGeneration = plan.Generation;
        }
        try
        {
            return await OpenAsync(plan, connection).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _streamId = null;
                if (ReferenceEquals(_connection, connection))
                {
                    _connection = null;
                    _connectionGeneration = -1;
                }
            }
        }
    }

    private async Task<LiveStop> OpenAsync(LivePlan plan, CancellationTokenSource connection)
    {
        if (_optionsFailure is { } invalid)
        {
            return Classify(invalid);
        }
        SseOpenOutcome opened;
        try
        {
            opened = await Database.Transport.PostStreamAsync<SseOpenOutcome>(
                LivePath,
                LiveWire.BuildRequest(plan.Entries, Options.MaxEventBytes),
                CollectionClient.EventStreamMediaType,
                static (response, stream) => new SseConnection(response, stream),
                connection.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (connection.IsCancellationRequested)
        {
            return Interrupted();
        }
        return opened switch
        {
            SseConnection stream => await PumpAsync(plan, stream, connection).ConfigureAwait(false),
            ApiFailure failure => Classify(failure),
        };
    }

    private async Task<LiveStop> PumpAsync(LivePlan plan, SseConnection stream, CancellationTokenSource connection)
    {
        await using (stream.ConfigureAwait(false))
        {
            MarkOpened(plan);
            var idleEnabled = IdleWatchdog.IsEnabled(Options.IdleTimeout);
            var idle = idleEnabled ? CancellationTokenSource.CreateLinkedTokenSource(connection.Token) : null;
            var watchdog = idle is not null ? new IdleWatchdog(TimeProvider, Options.IdleTimeout, idle) : null;
            var readToken = idle?.Token ?? connection.Token;
            Action? onActivity = watchdog is not null ? watchdog.Touch : null;
            try
            {
                using var reader = new ServerSentEventReader(stream.Stream, onActivity, Options.MaxEventBytes);
                while (true)
                {
                    if (connection.IsCancellationRequested)
                    {
                        return Interrupted();
                    }
                    ServerSentEvent received;
                    if (!reader.TryReadNext(out received, out var syncOutcome))
                    {
                        if (syncOutcome is { } syncVal)
                        {
                            var syncStop = syncVal switch
                            {
                                ServerSentEvent ev => Dispatch(ev),
                                SseStreamEnded ended => Ended(connection, watchdog, ended.Reason),
                                SseEventTooLarge tooLarge => TooLarge(connection, tooLarge.LimitBytes),
                                TransportFailure failure => Ended(connection, watchdog, failure.Message),
                            };
                            if (syncStop is { } syncResult)
                            {
                                return syncResult;
                            }
                            continue;
                        }
                        var outcome = await reader.ContinueReadAsync(readToken).ConfigureAwait(false);
                        if (connection.IsCancellationRequested)
                        {
                            return Interrupted();
                        }
                        if (outcome is ServerSentEvent asyncEvent)
                        {
                            received = asyncEvent;
                        }
                        else
                        {
                            var stop = outcome switch
                            {
                                ServerSentEvent ev => Dispatch(ev),
                                SseStreamEnded ended => Ended(connection, watchdog, ended.Reason),
                                SseEventTooLarge tooLarge => TooLarge(connection, tooLarge.LimitBytes),
                                TransportFailure failure => Ended(connection, watchdog, failure.Message),
                            };
                            if (stop is { } result)
                            {
                                return result;
                            }
                            continue;
                        }
                    }
                    if (Dispatch(received) is { } dispatched)
                    {
                        return dispatched;
                    }
                }
            }
            finally
            {
                watchdog?.Dispose();
                idle?.Dispose();
            }
        }
    }

    private LiveStop? Dispatch(ServerSentEvent received)
    {
        var type = received.EventType;
        if (ReferenceEquals(type, LiveWire.LiveEvent) || string.Equals(type, LiveWire.LiveEvent, StringComparison.Ordinal))
        {
            var cores = SnapshotCores();
            var materializePatches = false;
            for (var i = 0; i < cores.Length; i++)
            {
                if (cores[i].HasFeedSubscribers)
                {
                    materializePatches = true;
                    break;
                }
            }
            return LiveWire.ParseFrame(received.DataUtf8, _reuseAggregate ??= TryReuseAggregate, materializePatches) switch
            {
                LiveFrame frame => ApplyFrame(frame, cores),
                LiveWireInvalid invalid => ProtocolFailure(invalid.Message),
            };
        }
        if (string.Equals(type, LiveWire.ErrorEvent, StringComparison.Ordinal))
        {
            return LiveWire.ParseError(received.DataUtf8) switch
            {
                LiveServerError error => ServerError(error),
                LiveWireInvalid invalid => ProtocolFailure(invalid.Message),
            };
        }
        if (string.Equals(type, LiveWire.RevokedEvent, StringComparison.Ordinal))
        {
            return new LiveTerminated(new LiveError(LiveErrorCodes.Revoked, LiveWire.Reason(received.DataUtf8, type), Retryable: false));
        }
        if (string.Equals(type, LiveWire.ClosedEvent, StringComparison.Ordinal))
        {
            return new LiveTerminated(new LiveError(LiveErrorCodes.Closed, LiveWire.Reason(received.DataUtf8, type), Retryable: false));
        }
        if (string.Equals(type, LiveWire.ShutdownEvent, StringComparison.Ordinal))
        {
            return new LiveShutdown(LiveWire.Reason(received.DataUtf8, type), received.RetryMilliseconds);
        }
        return null;
    }

    private LiveQueryCore[] SnapshotCores()
    {
        lock (_gate)
        {
            if (_cachedCores is { } cached && _cachedCoresGeneration == _generation && cached.Length == _queries.Count)
            {
                return cached;
            }
            var snapshot = _queries.ToArray();
            _cachedCores = snapshot;
            _cachedCoresGeneration = _generation;
            return snapshot;
        }
    }

    private LiveStop? ApplyFrame(LiveFrame frame, LiveQueryCore[] cores)
    {
        var recovered = _oversized;
        _applied = true;
        _oversized = false;
        lock (_gate)
        {
            if (frame.Watermark is { } observed)
            {
                _watermark = observed;
            }
            if (frame.StreamId is { } streamId)
            {
                _streamId = streamId;
            }
            if (recovered)
            {
                _status = LiveStatus.Live;
            }
        }
        if (recovered)
        {
            for (var i = 0; i < cores.Length; i++)
            {
                cores[i].OnOpened();
            }
        }
        string? integrity = null;
        if (cores.Length == 1 && frame.Queries.Count == 1 && string.Equals(cores[0].Name, frame.Queries[0].Key, StringComparison.Ordinal))
        {
            var single = cores[0];
            var outcome = single.Advance(frame.Queries[0].Value, frame.PositionOf(single.Name));
            if (outcome is LiveIntegrityFailed singleFailed)
            {
                integrity = singleFailed.Message;
            }
            single.Flush();
        }
        else
        {
            for (var i = 0; i < cores.Length; i++)
            {
                var core = cores[i];
                var outcome = core.Advance(QueryFrameOf(frame, core.Name), frame.PositionOf(core.Name));
                if (integrity is null && outcome is LiveIntegrityFailed failed)
                {
                    integrity = failed.Message;
                }
            }
            for (var i = 0; i < cores.Length; i++)
            {
                cores[i].Flush();
            }
        }
        EvaluateSettled();
        if (integrity is { } message)
        {
            return new LiveIntegrityReset(message);
        }
        return null;
    }

    private static LiveQueryFrame? QueryFrameOf(LiveFrame frame, string name)
    {
        foreach (var (alias, queryFrame) in frame.Queries)
        {
            if (string.Equals(alias, name, StringComparison.Ordinal))
            {
                return queryFrame;
            }
        }
        return null;
    }

    private LiveStop? ServerError(LiveServerError received)
    {
        var error = new LiveError(received.Code, received.Message, received.Retryable);
        if (received.Query is { } name)
        {
            LiveQueryCore? target;
            lock (_gate)
            {
                target = _queries.Find(core => string.Equals(core.Name, name, StringComparison.Ordinal));
            }
            target?.OnServerError(error);
            EvaluateSettled();
            return null;
        }
        if (received.Retryable)
        {
            return new LiveReconnect(error, null);
        }
        return new LiveRejected(error);
    }

    private LiveReconnect ProtocolFailure(string message)
    {
        List<LiveQueryCore> cores;
        lock (_gate)
        {
            cores = [.. _queries];
        }
        foreach (var core in cores)
        {
            core.InvalidateResume();
        }
        return new LiveReconnect(new LiveError(LiveErrorCodes.ProtocolError, message, Retryable: true), null);
    }

    private LiveReconnect StreamFault(Exception exception) =>
        ProtocolFailure($"The live stream failed and will resync: {Describe(exception)}");

    internal static string Describe(Exception exception) => $"{exception.GetType().Name}: {exception.Message}";

    private LiveStop Ended(CancellationTokenSource connection, IdleWatchdog? watchdog, string reason)
    {
        if (connection.IsCancellationRequested)
        {
            return Interrupted();
        }
        var message = watchdog is { Fired: true }
            ? string.Create(CultureInfo.InvariantCulture, $"No live data or heartbeat arrived for {Options.IdleTimeout.TotalSeconds:0.#}s.")
            : $"The live stream ended: {reason}";
        return new LiveReconnect(new LiveError(StreamInterrupted, message, Retryable: true), null);
    }

    private LiveStop TooLarge(CancellationTokenSource connection, int limitBytes)
    {
        if (connection.IsCancellationRequested)
        {
            return Interrupted();
        }
        _oversized = true;
        var message = ServerSentEventReader.TooLargeMessage(limitBytes, "LiveSessionOptions.MaxEventBytes");
        return new LiveReconnect(new LiveError(LiveErrorCodes.EventTooLarge, message, Retryable: true), null);
    }

    private LiveStop Interrupted() =>
        _disposedToken.IsCancellationRequested ? new LiveStopped() : new LiveQuerySetChanged();

    private static LiveStop Classify(ApiFailure failure)
    {
        var error = new LiveError(failure.Code, failure.Message, !failure.EndsStream);
        return failure.EndsStream ? new LiveRejected(error) : new LiveReconnect(error, failure.RetryAfterSeconds);
    }

    private LiveDecision Reconnect(LiveReconnect reconnect, LivePlan plan)
    {
        if (_applied && !_oversized)
        {
            _attempt = 0;
        }
        _applied = false;
        _attempt++;
        if (_attempt > Options.MaxReconnectAttempts)
        {
            _attempt = 0;
            var exhausted = new LiveError(
                LiveErrorCodes.ReconnectExhausted,
                $"The live stream could not be re-established: {reconnect.Error.Message}",
                Retryable: false);
            return Reject(exhausted, plan);
        }
        var shown = _oversized ? reconnect.Error : null;
        Broadcast(LiveStatus.Reconnecting, core => core.OnDisconnected(shown));
        return new LiveDecision(Backoff(reconnect.RetryAfterSeconds), null, Stop: false);
    }

    private LiveDecision Shutdown(LiveShutdown shutdown)
    {
        _attempt = 0;
        Broadcast(LiveStatus.Reconnecting, static core => core.OnDisconnected(null));
        var delay = shutdown.RetryMilliseconds is { } milliseconds and > 0
            ? TimeSpan.FromMilliseconds(milliseconds)
            : Options.ReconnectDelay;
        return new LiveDecision(delay, null, Stop: false);
    }

    private LiveDecision Reject(LiveError error, LivePlan plan)
    {
        if (EndsOnRejection)
        {
            return Terminate(error);
        }
        _attempt = 0;
        Broadcast(LiveStatus.Error, core => core.OnFailure(error));
        EvaluateSettled();
        return new LiveDecision(null, plan.Generation, Stop: false);
    }

    private IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>? TryReuseAggregate(string queryName, ReadOnlySpan<byte> rawAggregate)
    {
        var cores = SnapshotCores();
        LiveQueryCore? target = null;
        for (var i = 0; i < cores.Length; i++)
        {
            var candidate = cores[i];
            if (string.Equals(candidate.Name, queryName, StringComparison.Ordinal))
            {
                target = candidate;
                break;
            }
        }
        return target?.TryReuseAggregate(rawAggregate);
    }

    private LiveDecision Terminate(LiveError error)
    {
        List<LiveQueryCore> cores;
        List<PendingMutation> settling;
        lock (_gate)
        {
            _terminated = true;
            _terminalError = error;
            _status = LiveStatus.Closed;
            cores = [.. _queries];
            _queries.Clear();
            settling = [.. _settling];
            _settling.Clear();
        }
        foreach (var core in cores)
        {
            core.Close(error);
        }
        AbortSettling(settling);
        return LiveDecision.Exit;
    }

    private void MarkOpened(LivePlan plan)
    {
        _applied = false;
        if (_oversized)
        {
            return;
        }
        _attempt = 0;
        lock (_gate)
        {
            _status = LiveStatus.Live;
        }
        foreach (var core in plan.Cores)
        {
            core.OnOpened();
        }
    }

    private void Broadcast(LiveStatus status, Action<LiveQueryCore> apply)
    {
        List<LiveQueryCore> cores;
        lock (_gate)
        {
            _status = status;
            cores = [.. _queries];
        }
        foreach (var core in cores)
        {
            apply(core);
        }
    }

    private TimeSpan Backoff(int? retryAfterSeconds)
    {
        var max = Options.MaxReconnectDelay;
        if (retryAfterSeconds is { } seconds and > 0)
        {
            var requested = TimeSpan.FromSeconds(seconds);
            return requested < max ? requested : max;
        }
        return FullJitter(_attempt);
    }

    internal TimeSpan FullJitter(int attempt)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 16);
        var ceiling = Math.Min(Options.ReconnectDelay.TotalMilliseconds * Math.Pow(2, exponent), Options.MaxReconnectDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * ceiling);
    }

    private async Task<bool> DelayAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, TimeProvider, _disposedToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private readonly record struct LiveDecision(TimeSpan? Delay, int? HoldGeneration, bool Stop)
    {
        public static LiveDecision Immediately { get; } = new(null, null, Stop: false);

        public static LiveDecision Exit { get; } = new(null, null, Stop: true);
    }
}
