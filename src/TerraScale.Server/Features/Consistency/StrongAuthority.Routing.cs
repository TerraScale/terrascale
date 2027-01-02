using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    public const string HopHeader = "X-TerraScale-Strong-Hop";

    private const int RetryAfterSeconds = 1;
    private const long MaxRetryableWriteBodyBytes = 256 * 1024;
    private static readonly TimeSpan ReadTransitionBudget = TimeSpan.FromMilliseconds(3500);
    private const int ReadRetryInitialDelayMs = 75;
    private const int ReadRetryStepDelayMs = 75;
    private const int ReadRetryMaxDelayMs = 250;

    internal async ValueTask<StrongRoute> RouteAsync(HttpContext context, DatabaseInfo database, CancellationToken cancellationToken, bool atHome = false)
    {
        Note(database);
        context.Response.OnStarting(static state =>
        {
            ReadCacheHeaders.ApplyNoStore(((HttpContext)state).Response);
            return Task.CompletedTask;
        }, context);
        if (Alone)
        {
            return new StrongServedHere();
        }

        if (IsChanging(database))
        {
            return new StrongModeChanged();
        }

        if (IsOutdated(database))
        {
            if (await _systemStore.GetDatabaseByNameAsync(database.ProjectId, database.Name, cancellationToken).ConfigureAwait(false) is DatabaseInfo latest)
            {
                if (IsOutdated(latest))
                {
                    RepairLater(latest);
                }
                else if (latest.Id == database.Id && latest.ConsistencyEpoch > database.ConsistencyEpoch)
                {
                    return new StrongModeChanged();
                }
            }

            return new StrongNotServed(Unavailable(context));
        }

        var state = atHome ? QueueStateFor(database) : StateFor(database);
        var value = context.Request.Headers[HopHeader].ToString();
        if (value.StartsWith("epoch=", StringComparison.Ordinal)
            && long.TryParse(value.AsSpan(6), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var epoch)
            && epoch < state.Epoch)
        {
            ForgetHop(context);
        }

        var isSafeRead = IsSafeToRepeat(context.Request) && !RegionProxyClient.HasRequestBody(context.Request);
        var forwarded = context.Request.Headers.ContainsKey(HopHeader);
        var canRetry = !forwarded && _discovery.GetPeers().Count > 0;
        var deadline = canRetry ? _time.GetTimestamp() + (long)(ReadTransitionBudget.TotalSeconds * _time.TimestampFrequency) : 0;
        var delayMs = ReadRetryInitialDelayMs;
        var retrying = false;

        while (true)
        {
            if (await TryRouteAsync(context, database, state, isSafeRead, forwarded, retrying, cancellationToken).ConfigureAwait(false) is { } resolved)
            {
                return resolved;
            }

            if (!canRetry || context.Response.HasStarted || cancellationToken.IsCancellationRequested)
            {
                return new StrongNotServed(Unavailable(context));
            }

            if (IsChanging(database) || IsOutdated(database))
            {
                return new StrongModeChanged();
            }

            var remainingMs = (deadline - _time.GetTimestamp()) * 1000.0 / _time.TimestampFrequency;
            if (remainingMs <= 0)
            {
                return new StrongNotServed(Unavailable(context));
            }

            var waitMs = (int)Math.Min(delayMs, Math.Ceiling(remainingMs));
            await Task.Delay(TimeSpan.FromMilliseconds(waitMs), _time, cancellationToken).ConfigureAwait(false);
            delayMs = Math.Min(delayMs + ReadRetryStepDelayMs, ReadRetryMaxDelayMs);
            retrying = true;
        }
    }

    private async ValueTask<StrongRoute?> TryRouteAsync(
        HttpContext context,
        DatabaseInfo database,
        StrongDatabase state,
        bool isSafeRead,
        bool forwarded,
        bool retrying,
        CancellationToken cancellationToken)
    {
        if (await CanReadAsync(state, cancellationToken).ConfigureAwait(false))
        {
            return await ServeHereAsync(context, state, cancellationToken).ConfigureAwait(false);
        }

        if ((state.Entry is null || retrying) && await FindOwnerAsync(state, cancellationToken).ConfigureAwait(false) is null)
        {
            if (IsChanging(database) || IsOutdated(database)) { return new StrongModeChanged(); }
            return await ForwardToRegionAsync(context, state, isSafeRead, forwarded, cancellationToken).ConfigureAwait(false);
        }

        if (IsChanging(database) || IsOutdated(database)) { return new StrongModeChanged(); }
        if (state.Serving && await CanReadAsync(state, cancellationToken).ConfigureAwait(false))
        {
            return await ServeHereAsync(context, state, cancellationToken).ConfigureAwait(false);
        }

        if (forwarded || state.Entry?.Owner == _config.Node)
        {
            await FindOwnerAsync(state, cancellationToken).ConfigureAwait(false);
            if (IsChanging(database) || IsOutdated(database)) { return new StrongModeChanged(); }
            if (await CanReadAsync(state, cancellationToken).ConfigureAwait(false))
            {
                return await ServeHereAsync(context, state, cancellationToken).ConfigureAwait(false);
            }
            if (forwarded) { return new StrongNotServed(Unavailable(context)); }
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (state.Entry is not { } entry || string.Equals(entry.Owner, _config.Node, StringComparison.Ordinal) || _discovery.Find(entry.Owner) is not { } peer)
            {
                break;
            }

            switch (await ForwardAsync(context, state, peer, isSafeRead, forwarded, cancellationToken).ConfigureAwait(false))
            {
                case StrongForwarded:
                    return new StrongForwarded();
                case StrongModeChanged changed:
                    return changed;
                case StrongNotServed refused:
                    return refused;
                case StrongServedHere:
                    break;
            }

            if (await FindOwnerAsync(state, cancellationToken).ConfigureAwait(false) is not { } latest || latest == entry)
            {
                break;
            }

            if (await CanReadAsync(state, cancellationToken).ConfigureAwait(false))
            {
                return await ServeHereAsync(context, state, cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }

    private async ValueTask<StrongRoute> ServeHereAsync(HttpContext context, StrongDatabase state, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref state.SeeksCopy) && !IsSafeToRepeat(context.Request))
        {
            await WaitForCopyAsync(state, cancellationToken).ConfigureAwait(false);
            if (!state.Serving)
            {
                return new StrongNotServed(Unavailable(context));
            }
        }

        RewindBodyIfSeekable(context.Request);
        return new StrongServedHere();
    }

    internal async ValueTask<bool> CanWriteSchemaHereAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        if (Alone)
        {
            return true;
        }

        if (!string.Equals(await QueueOwnerNodeAsync(database, cancellationToken).ConfigureAwait(false), _config.Node, StringComparison.Ordinal))
        {
            return false;
        }

        var state = QueueStateFor(database);
        await WaitForCopyAsync(state, cancellationToken).ConfigureAwait(false);
        return state.Serving;
    }

    private StrongDatabase QueueStateFor(DatabaseInfo database) =>
        database.IsRegional ? StateFor(database, HomeRegion(database)) : StateFor(database);

    private async ValueTask<StrongOwner?> FindOwnerAsync(StrongDatabase state, CancellationToken cancellationToken) =>
        await RefreshAsync(state, cancellationToken).ConfigureAwait(false) switch
        {
            StrongEntryFound or StrongEntryWritten => state.Entry,
            StrongEntryMissing => await CreateOwnerAsync(state, cancellationToken).ConfigureAwait(false),
            StrongStoreUnreachable => null,
        };

    private async ValueTask<StrongRoute?> ForwardToRegionAsync(
        HttpContext context,
        StrongDatabase state,
        bool isSafeRead,
        bool forwarded,
        CancellationToken cancellationToken)
    {
        if (AllowsHere(state) || forwarded)
        {
            return null;
        }

        foreach (var peer in DatabaseRegionProxyMiddleware.SelectTargetPeers(_discovery, state.Regions ?? []))
        {
            switch (await ForwardAsync(context, state, peer, isSafeRead, forwarded, cancellationToken).ConfigureAwait(false))
            {
                case StrongForwarded:
                    return new StrongForwarded();
                case StrongModeChanged changed:
                    return changed;
                case StrongNotServed refused:
                    return refused;
                case StrongServedHere:
                    break;
            }
        }

        return null;
    }

    private async ValueTask<StrongRoute> ForwardAsync(
        HttpContext context,
        StrongDatabase state,
        PeerDescriptor peer,
        bool isSafeRead,
        bool forwarded,
        CancellationToken cancellationToken)
    {
        var asked = state.Entry is { } entry && string.Equals(entry.Owner, peer.Node, StringComparison.Ordinal) ? entry : null;
        if (!forwarded && !isSafeRead && !context.Request.Body.CanSeek && !context.WebSockets.IsWebSocketRequest
            && (context.Request.ContentLength is >= 0 and <= MaxRetryableWriteBodyBytes
                || (context.Request.ContentLength is null
                    && context.Request.ContentType is { } contentType
                    && contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))))
        {
            context.Request.EnableBuffering(bufferThreshold: (int)MaxRetryableWriteBodyBytes);
        }

        var canReplay = isSafeRead || !RegionProxyClient.HasRequestBody(context.Request) || context.Request.Body.CanSeek;
        var canDefer = !forwarded && canReplay;
        RewindBodyIfSeekable(context.Request);

        using var readBudget = _proxy.StartReadBudget(context.Request);
        context.Request.Headers[HopHeader] = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"epoch={state.Epoch}");
        RegionProxyOutcome outcome;
        try
        {
            outcome = await _proxy.ForwardAsync(
                context,
                peer,
                state.Regions,
                readBudget?.Token ?? CancellationToken.None,
                cancellationToken,
                deferRetryableUnavailable: canDefer).ConfigureAwait(false);
        }
        finally
        {
            context.Request.Headers.Remove(HopHeader);
        }

        return outcome switch
        {
            RegionProxied proxied => Forwarded(state, asked, proxied.StatusCode),
            RegionProxyDeferred => Deferred(context, state, asked),
            RegionProxyTransportFailed failed => AfterTransportFailure(context, state, asked, failed.Connected, isSafeRead, canReplay),
            RegionProxyTimedOut => new StrongNotServed(Unavailable(context)),
        };
    }

    private StrongRoute Forwarded(StrongDatabase state, StrongOwner? asked, int statusCode)
    {
        if (asked is not null)
        {
            NoteOwnerAnswer(state, served: statusCode != StatusCodes.Status503ServiceUnavailable);
        }

        if (statusCode == StatusCodes.Status503ServiceUnavailable && !state.Serving)
        {
            state.Forget(asked);
        }

        return new StrongForwarded();
    }

    private StrongRoute Deferred(HttpContext context, StrongDatabase state, StrongOwner? asked)
    {
        if (asked is not null)
        {
            NoteOwnerAnswer(state, served: false);
        }

        state.Forget(asked);
        RewindBodyIfSeekable(context.Request);
        return new StrongServedHere();
    }

    private static StrongRoute AfterTransportFailure(
        HttpContext context,
        StrongDatabase state,
        StrongOwner? asked,
        bool connected,
        bool isSafeRead,
        bool canReplay)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return new StrongForwarded();
        }

        if (!connected)
        {
            state.Forget(asked);
            if (canReplay)
            {
                RewindBodyIfSeekable(context.Request);
                return new StrongServedHere();
            }

            return new StrongNotServed(Unavailable(context));
        }

        if (isSafeRead)
        {
            return new StrongServedHere();
        }

        if (!state.Serving)
        {
            state.Forget(asked);
        }

        return new StrongNotServed(RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, UndecidedCode, TerraScale.Engine.DocumentEngine.StrongUndecidedDetail));
    }

    private static void RewindBodyIfSeekable(HttpRequest request)
    {
        if (request.Body.CanSeek && request.Body.Position != 0)
        {
            request.Body.Position = 0;
        }
    }

    private static bool IsSafeToRepeat(HttpRequest request) => HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);

    internal static void ForgetHop(HttpContext context) => context.Request.Headers.Remove(HopHeader);

    internal static IResult Unavailable(HttpContext context)
    {
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (context.Request.Headers.ContainsKey(HopHeader))
        {
            context.Response.Headers[RegionProxyClient.NothingWrittenHeader] = "1";
        }

        return RequestAuth.ErrorResult(
            StatusCodes.Status503ServiceUnavailable,
            UnavailableCode,
            "The server that owns this strongly consistent database cannot be reached right now; nothing was written. Retry after the Retry-After delay.");
    }

    internal async ValueTask<string?> QueueOwnerNodeAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        if (Alone)
        {
            return _config.Node;
        }

        var state = QueueStateFor(database);
        if (await CanReadAsync(state, cancellationToken).ConfigureAwait(false))
        {
            return _config.Node;
        }

        var owner = state.Entry ?? await FindOwnerAsync(state, cancellationToken).ConfigureAwait(false);
        return owner is null || string.Equals(owner.Owner, _config.Node, StringComparison.Ordinal) ? null : owner.Owner;
    }

    internal async ValueTask<string?> WhyNotOfferedAsync(IReadOnlyList<string> regions, CancellationToken cancellationToken)
    {
        if (Alone)
        {
            return null;
        }

        if (_owners is null)
        {
            return "This consistency needs the message broker, which this server does not have.";
        }

        var peers = PeersOf(regions);
        var answers = await Task.WhenAll(peers.Select(peer => _peers.PingAsync(peer, cancellationToken).AsTask())).ConfigureAwait(false);
        var silent = Array.FindIndex(answers, static answer => answer is null);
        return silent < 0
            ? null
            : $"A server of the database in {peers[silent].Region} cannot be reached. The first use of this consistency needs every server once. Retry shortly.";
    }

    private PeerDescriptor[] PeersOf(IReadOnlyList<string> regions) =>
        [.. _discovery.GetPeers().Where(peer => DatabaseRegions.AllowsRegion(regions, peer.Region))];

    internal async ValueTask<(int Status, StrongPeerAnswer Answer)> OperatorMoveAsync(DatabaseInfo database, string toNode, CancellationToken cancellationToken)
    {
        var region = string.Equals(toNode, _config.Node, StringComparison.Ordinal) ? _config.Region : _discovery.Find(toNode)?.Region;
        if (region is null || !DatabaseRegions.AllowsRegion(database.Regions, region))
        {
            return (StatusCodes.Status409Conflict, new StrongPeerAnswer(false, $"Server '{toNode}' is not in the database's regions."));
        }

        var state = database.IsRegional ? StateFor(database, region.ToLowerInvariant()) : StateFor(database);
        if (state.Serving)
        {
            return Answered(await MoveAsync(state, toNode, cancellationToken).ConfigureAwait(false));
        }

        var owner = await FindOwnerAsync(state, cancellationToken).ConfigureAwait(false);
        if (owner is null || _discovery.Find(owner.Owner) is not { } peer)
        {
            return (StatusCodes.Status503ServiceUnavailable, new StrongPeerAnswer(false, "The owner cannot be reached.", Entry: owner));
        }

        var answer = await _peers.PostAsync(peer, "move", new StrongMoveRequest(state.Key, toNode), StrongPeerClient.SyncTimeout, cancellationToken).ConfigureAwait(false);
        await FindOwnerAsync(state, cancellationToken).ConfigureAwait(false);
        return Answered(answer ?? new StrongPeerAnswer(false, "The owner did not answer.", Entry: state.Entry));
    }

    private static (int Status, StrongPeerAnswer Answer) Answered(StrongPeerAnswer answer) =>
        (answer.Ok ? StatusCodes.Status200OK : StatusCodes.Status409Conflict, answer);
}
