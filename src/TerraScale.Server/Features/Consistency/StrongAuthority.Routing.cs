using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    public const string HopHeader = "X-TerraScale-Strong-Hop";

    private const int RetryAfterSeconds = 1;

    private static readonly TimeSpan BackupWait = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan BackupPoll = TimeSpan.FromMilliseconds(20);

    internal async ValueTask<StrongRoute> RouteAsync(HttpContext context, DatabaseInfo database, CancellationToken cancellationToken, bool reads = false, bool atHome = false)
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

        var state = atHome ? QueueStateFor(database) : StateFor(database);
        if (await CanReadAsync(state, cancellationToken).ConfigureAwait(false))
        {
            return await ServeHereAsync(context, state, reads, cancellationToken).ConfigureAwait(false);
        }

        if (state.Entry is null && await FindOwnerAsync(state, cancellationToken).ConfigureAwait(false) is null)
        {
            return await ForwardToRegionAsync(context, state, cancellationToken).ConfigureAwait(false);
        }

        if (state.Serving && await CanReadAsync(state, cancellationToken).ConfigureAwait(false))
        {
            return await ServeHereAsync(context, state, reads, cancellationToken).ConfigureAwait(false);
        }

        if (context.Request.Headers.ContainsKey(HopHeader))
        {
            await FindOwnerAsync(state, cancellationToken).ConfigureAwait(false);
            return new StrongNotServed(Unavailable(context));
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (state.Entry is not { } entry || string.Equals(entry.Owner, _config.Node, StringComparison.Ordinal) || _discovery.Find(entry.Owner) is not { } peer)
            {
                break;
            }

            switch (await ForwardAsync(context, state, peer, cancellationToken).ConfigureAwait(false))
            {
                case StrongForwarded:
                    return new StrongForwarded();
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
                return await ServeHereAsync(context, state, reads, cancellationToken).ConfigureAwait(false);
            }
        }

        return new StrongNotServed(Unavailable(context));
    }

    private async ValueTask<StrongRoute> ServeHereAsync(HttpContext context, StrongDatabase state, bool reads, CancellationToken cancellationToken)
    {
        if (state.CanCommit || reads || !MayWrite(context))
        {
            return new StrongServedHere();
        }

        state.Wanted.TrySetResult();
        Kick(state);
        var startedAt = _time.GetTimestamp();
        while (state.Serving && _time.GetElapsedTime(startedAt) < BackupWait)
        {
            await Task.Delay(BackupPoll, _time, cancellationToken).ConfigureAwait(false);
            if (state.CanCommit)
            {
                return new StrongServedHere();
            }
        }

        return new StrongNotServed(Unavailable(context));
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
        state.Wanted.TrySetResult();
        var startedAt = _time.GetTimestamp();
        while (state.Serving && !state.CanCommit && _time.GetElapsedTime(startedAt) < BackupWait)
        {
            Kick(state);
            await Task.Delay(BackupPoll, _time, cancellationToken).ConfigureAwait(false);
        }

        return state.CanCommit;
    }

    private StrongDatabase QueueStateFor(DatabaseInfo database) =>
        database.IsRegional ? StateFor(database, HomeRegion(database)) : StateFor(database);

    private static bool MayWrite(HttpContext context) =>
        !IsSafeToRepeat(context.Request)
        && ParsedDatabaseRouteFeature.GetOrParse(context) is not ({ IsReadOnlyPostPath: true } or { IsCountEndpoint: true });

    private async ValueTask<StrongOwner?> FindOwnerAsync(StrongDatabase state, CancellationToken cancellationToken) =>
        await RefreshAsync(state, cancellationToken).ConfigureAwait(false) switch
        {
            StrongEntryFound or StrongEntryWritten => state.Entry,
            StrongEntryMissing => await CreateOwnerAsync(state, cancellationToken).ConfigureAwait(false),
            StrongStoreUnreachable => null,
        };

    private async ValueTask<StrongRoute> ForwardToRegionAsync(HttpContext context, StrongDatabase state, CancellationToken cancellationToken)
    {
        if (AllowsHere(state) || context.Request.Headers.ContainsKey(HopHeader))
        {
            return new StrongNotServed(Unavailable(context));
        }

        foreach (var peer in DatabaseRegionProxyMiddleware.SelectTargetPeers(_discovery, state.Regions ?? []))
        {
            switch (await ForwardAsync(context, state, peer, cancellationToken).ConfigureAwait(false))
            {
                case StrongForwarded:
                    return new StrongForwarded();
                case StrongNotServed refused:
                    return refused;
                case StrongServedHere:
                    break;
            }
        }

        return new StrongNotServed(Unavailable(context));
    }

    private async ValueTask<StrongRoute> ForwardAsync(HttpContext context, StrongDatabase state, PeerDescriptor peer, CancellationToken cancellationToken)
    {
        var asked = state.Entry is { } entry && string.Equals(entry.Owner, peer.Node, StringComparison.Ordinal) ? entry : null;
        using var readBudget = _proxy.StartReadBudget(context.Request);
        context.Request.Headers[HopHeader] = "1";
        RegionProxyOutcome outcome;
        try
        {
            outcome = await _proxy.ForwardAsync(context, peer, state.Regions, readBudget?.Token ?? CancellationToken.None, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            context.Request.Headers.Remove(HopHeader);
        }

        return outcome switch
        {
            RegionProxied proxied => Forwarded(state, asked, proxied.StatusCode),
            RegionProxyTransportFailed failed => AfterTransportFailure(context, state, asked, failed.Connected),
            RegionProxyTimedOut => new StrongNotServed(Unavailable(context)),
        };
    }

    private static StrongRoute Forwarded(StrongDatabase state, StrongOwner? asked, int statusCode)
    {
        if (statusCode == StatusCodes.Status503ServiceUnavailable && !state.Serving)
        {
            state.Forget(asked);
        }

        return new StrongForwarded();
    }

    private static StrongRoute AfterTransportFailure(HttpContext context, StrongDatabase state, StrongOwner? asked, bool connected)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return new StrongForwarded();
        }

        if (!connected || IsSafeToRepeat(context.Request))
        {
            return new StrongServedHere();
        }

        if (!state.Serving)
        {
            state.Forget(asked);
        }

        return new StrongNotServed(RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, UndecidedCode, TerraScale.Engine.DocumentEngine.StrongUndecidedDetail));
    }

    private static bool IsSafeToRepeat(HttpRequest request) => HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);

    internal static IResult Unavailable(HttpContext context)
    {
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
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

    internal async ValueTask<string?> WhyNotOfferedAsync(IReadOnlyList<string> regions, string consistency, CancellationToken cancellationToken)
    {
        if (Alone)
        {
            return null;
        }

        if (_owners is null)
        {
            return "Strong consistency needs the message broker, which this server does not have.";
        }

        var peers = _discovery.GetPeers().Where(peer => DatabaseRegions.AllowsRegion(regions, peer.Region)).ToArray();
        var servers = peers.Select(static peer => peer.Region).ToList();
        if (DatabaseRegions.AllowsRegion(regions, _config.Region))
        {
            servers.Add(_config.Region);
        }

        if (consistency is DatabaseConsistency.Regional)
        {
            var tooFew = regions.Where(region => servers.Count(server => string.Equals(server, region, StringComparison.OrdinalIgnoreCase)) < 2).ToArray();
            if (tooFew.Length > 0 || regions.Count == 0)
            {
                return $"A regionally consistent database needs at least two servers in each of its regions, and {string.Join(", ", tooFew)} has fewer. Choose other regions, or consistency 'strong', which needs two servers in all regions together.";
            }
        }
        else if (servers.Count < 2)
        {
            return $"A strongly consistent database needs at least two servers in its regions, and {string.Join(", ", regions)} has {servers.Count}. Add another region.";
        }

        var answers = await Task.WhenAll(peers.Select(peer => _peers.PingAsync(peer, cancellationToken).AsTask())).ConfigureAwait(false);
        return Array.TrueForAll(answers, static answer => answer is not null)
            ? null
            : "Every server in the database's regions must be reachable to create a strongly consistent database. Retry shortly.";
    }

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
