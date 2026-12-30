using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal sealed class AppTraceCluster(
    AppTraceConfig config,
    AppTraceStore store,
    PeerDiscovery discovery,
    AppTracePeerClient peers,
    TimeProvider timeProvider) : IDisposable
{
    public const int MaxConcurrentReads = 16;

    private readonly SemaphoreSlim _fanOut = new(MaxConcurrentReads, MaxConcurrentReads);

    public void Dispose() => _fanOut.Dispose();

    public async ValueTask<AppTraceListQueryOutcome> ListAsync(
        AppKey key,
        AppTraceListQuery query,
        bool askPeers,
        CancellationToken cancellationToken)
    {
        var listed = discovery.GetPeers();
        var started = timeProvider.GetTimestamp();
        var immediate = askPeers && listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (askPeers && listed.Count > 0 && await _fanOut.WaitAsync(AppTraceConfig.PeerTimeout, cancellationToken).ConfigureAwait(false));
        var budget = immediate
            ? AppTraceConfig.PeerTimeout
            : AppTraceConfig.PeerTimeout - timeProvider.GetElapsedTime(started);

        var peerTasks = new List<Task<PeerListShare>>(listed.Count);
        AppTraceLocalListOutcome localOutcome;
        try
        {
            foreach (var peer in listed)
            {
                if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
                {
                    continue;
                }

                peerTasks.Add(fanOut
                    ? FetchListShareAsync(peer, key, query, budget, cancellationToken)
                    : Task.FromResult(new PeerListShare(
                        peer.Node,
                        peer.Region,
                        null,
                        new AppTraceMissingNode(
                            peer.Node,
                            peer.Region,
                            DateTimeOffset.FromUnixTimeMilliseconds(query.FromMs),
                            askPeers ? "read fan-out limit reached" : FirstPaint.PendingReason))));
            }

            localOutcome = await store.ListLocalAsync(key, query, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        if (localOutcome is AppTraceStorageFailure failure)
        {
            return failure;
        }

        var local = localOutcome is AppTraceLocalList ok ? ok.Items : [];
        var merged = new Dictionary<string, AppTraceSummary>(local.Count, StringComparer.Ordinal);
        for (var i = 0; i < local.Count; i++)
        {
            merged[local[i].SpanId] = local[i];
        }

        var nodes = new List<AppTraceNodeCoverage>(peerTasks.Count + 1)
        {
            new(config.Node, config.Region),
        };
        var missing = new List<AppTraceMissingNode>();

        foreach (var task in peerTasks)
        {
            var share = task.Result;
            if (share.Missing is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.Add(new AppTraceNodeCoverage(share.Node, share.Region));
            if (share.Partial is { } partial)
            {
                for (var i = 0; i < partial.Items.Count; i++)
                {
                    var item = partial.Items[i];
                    if (query.Matches(item))
                    {
                        merged.TryAdd(item.SpanId, item);
                    }
                }
            }
        }

        var items = merged.Values.ToList();
        AppTraceStore.SortSummaries(items, query.Sort);
        if (items.Count > query.Limit)
        {
            items.RemoveRange(query.Limit, items.Count - query.Limit);
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        var coverage = new AppTraceCoverage(missing.Count == 0, nodes, missing);

        return new AppTraceListResponse(
            key.ProjectId,
            key.Name,
            query.Range,
            DateTimeOffset.FromUnixTimeMilliseconds(query.FromMs),
            DateTimeOffset.FromUnixTimeMilliseconds(query.ToMs),
            items,
            coverage);
    }

    public async ValueTask<AppTraceGetQueryOutcome> GetWaterfallAsync(
        AppKey key,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (!W3cTraceContext.IsValidTraceId(traceId))
        {
            return new AppTraceInvalidQuery("invalid_trace_id", "traceId must be 32 lowercase hexadecimal characters.");
        }

        var listed = discovery.GetPeers();
        var started = timeProvider.GetTimestamp();
        var immediate = listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (listed.Count > 0 && await _fanOut.WaitAsync(AppTraceConfig.PeerTimeout, cancellationToken).ConfigureAwait(false));
        var budget = immediate
            ? AppTraceConfig.PeerTimeout
            : AppTraceConfig.PeerTimeout - timeProvider.GetElapsedTime(started);

        var peerTasks = new List<Task<PeerGetShare>>(listed.Count);
        AppTraceLocalGetOutcome localOutcome;
        try
        {
            foreach (var peer in listed)
            {
                if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
                {
                    continue;
                }

                peerTasks.Add(fanOut
                    ? FetchGetShareAsync(peer, key.ProjectId, traceId, budget, cancellationToken)
                    : Task.FromResult(new PeerGetShare(
                        peer.Node,
                        peer.Region,
                        null,
                        new AppTraceMissingNode(
                            peer.Node,
                            peer.Region,
                            timeProvider.GetUtcNow(),
                            "read fan-out limit reached"))));
            }

            localOutcome = await store.GetLocalAsync(key.ProjectId, traceId, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        if (localOutcome is AppTraceStorageFailure failure)
        {
            return failure;
        }

        var segments = new List<StoredTraceSegment>();
        if (localOutcome is AppTraceLocalGet local)
        {
            segments.AddRange(local.Segments);
        }

        var nodes = new List<AppTraceNodeCoverage>(peerTasks.Count + 1)
        {
            new(config.Node, config.Region),
        };
        var missing = new List<AppTraceMissingNode>();

        foreach (var task in peerTasks)
        {
            var share = task.Result;
            if (share.Missing is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.Add(new AppTraceNodeCoverage(share.Node, share.Region));
            if (share.Partial is { } partial)
            {
                segments.AddRange(partial.Segments);
            }
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        var coverage = new AppTraceCoverage(missing.Count == 0, nodes, missing);

        return AppTraceWaterfall.Build(key.ProjectId, key.Name, traceId, segments, coverage);
    }

    private async Task<PeerListShare> FetchListShareAsync(
        PeerDescriptor peer,
        AppKey key,
        AppTraceListQuery query,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var outcome = await peers.FetchListAsync(peer, key, query, budget, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppTracePartialListResponse partial => new PeerListShare(peer.Node, peer.Region, partial, null),
            AppTracePeerUnreachable unreachable => new PeerListShare(
                peer.Node,
                peer.Region,
                null,
                new AppTraceMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeMilliseconds(query.FromMs), unreachable.Reason)),
            AppTracePeerRejected rejected => new PeerListShare(
                peer.Node,
                peer.Region,
                null,
                new AppTraceMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeMilliseconds(query.FromMs), rejected.Reason)),
        };
    }

    private async Task<PeerGetShare> FetchGetShareAsync(
        PeerDescriptor peer,
        string projectId,
        string traceId,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var outcome = await peers.FetchTraceAsync(peer, projectId, traceId, budget, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppTracePartialGetResponse partial => new PeerGetShare(peer.Node, peer.Region, partial, null),
            AppTracePeerUnreachable unreachable => new PeerGetShare(
                peer.Node,
                peer.Region,
                null,
                new AppTraceMissingNode(peer.Node, peer.Region, timeProvider.GetUtcNow(), unreachable.Reason)),
            AppTracePeerRejected rejected => new PeerGetShare(
                peer.Node,
                peer.Region,
                null,
                new AppTraceMissingNode(peer.Node, peer.Region, timeProvider.GetUtcNow(), rejected.Reason)),
        };
    }

    private readonly record struct PeerListShare(
        string Node,
        string Region,
        AppTracePartialListResponse? Partial,
        AppTraceMissingNode? Missing);

    private readonly record struct PeerGetShare(
        string Node,
        string Region,
        AppTracePartialGetResponse? Partial,
        AppTraceMissingNode? Missing);
}
