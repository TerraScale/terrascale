using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed class AppErrorCluster(
    AppErrorConfig config,
    AppErrorStore localStore,
    AppErrorIssueStore issueStore,
    PeerDiscovery discovery,
    AppErrorPeerClient peers,
    TimeProvider timeProvider,
    AppErrorSymbolicationService? symbolication = null) : IDisposable
{
    public const int MaxConcurrentReads = 16;

    private readonly SemaphoreSlim _fanOut = new(MaxConcurrentReads, MaxConcurrentReads);

    public void Dispose() => _fanOut.Dispose();

    public ValueTask<AppErrorIssueListOutcome> ListIssuesAsync(
        AppKey key, AppErrorListQuery query, bool askPeers, CancellationToken cancellationToken)
    {
        var resolved = ErrorTrendWindow.Resolve(query.Range, timeProvider.GetUtcNow());
        return resolved is ErrorTrendWindow window
            ? ListIssuesInWindowAsync(key, window, query, askPeers, cancellationToken)
            : ValueTask.FromResult<AppErrorIssueListOutcome>(resolved is AppErrorInvalidRequest invalid
                ? invalid
                : new AppErrorInvalidRequest("invalid_range", "Invalid time range."));
    }

    private async ValueTask<AppErrorIssueListOutcome> ListIssuesInWindowAsync(
        AppKey key, ErrorTrendWindow window, AppErrorListQuery query, bool askPeers, CancellationToken cancellationToken)
    {
        var replicated = await issueStore.ListByAppAsync(key, cancellationToken).ConfigureAwait(false);
        var (partials, coverage, failure) = await FanOutSummaryAsync(key, window, query.TenantId, askPeers, cancellationToken).ConfigureAwait(false);
        if (failure is { } err)
        {
            return err;
        }

        return AppErrorMerge.MergeList(key, window, replicated, partials, coverage, query);
    }

    public ValueTask<AppErrorIssueDetailOutcome> GetIssueDetailAsync(
        AppKey key, string fingerprint, string? range, int eventLimit, CancellationToken cancellationToken)
    {
        if (!ErrorGrouping.IsValidFingerprint(fingerprint))
        {
            return ValueTask.FromResult<AppErrorIssueDetailOutcome>(
                new AppErrorInvalidRequest("invalid_issue", "Issue id must be a 32-character lowercase hex fingerprint."));
        }

        var resolved = ErrorTrendWindow.Resolve(range, timeProvider.GetUtcNow());
        return resolved is ErrorTrendWindow window
            ? GetIssueDetailInWindowAsync(key, fingerprint, window, eventLimit, cancellationToken)
            : ValueTask.FromResult<AppErrorIssueDetailOutcome>(resolved is AppErrorInvalidRequest invalid
                ? invalid
                : new AppErrorInvalidRequest("invalid_range", "Invalid time range."));
    }

    private async ValueTask<AppErrorIssueDetailOutcome> GetIssueDetailInWindowAsync(
        AppKey key, string fingerprint, ErrorTrendWindow window, int eventLimit, CancellationToken cancellationToken)
    {
        var aliased = await localStore.TryResolveAliasAsync(key, fingerprint, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(aliased))
        {
            fingerprint = aliased;
        }

        var loaded = await issueStore.GetAsync(key, fingerprint, cancellationToken).ConfigureAwait(false);
        if (loaded is AppErrorStorageFailure storageErr)
        {
            return storageErr;
        }

        var replicated = loaded is AppErrorIssueRecord found ? found : null;
        var (partials, coverage, failure) = await FanOutDetailAsync(key, fingerprint, window, eventLimit, cancellationToken).ConfigureAwait(false);
        if (failure is { } err)
        {
            return err;
        }

        var hasAnyData = replicated is not null;
        if (!hasAnyData)
        {
            for (var i = 0; i < partials.Count; i++)
            {
                if (partials[i].Issue is not null || partials[i].Events.Count > 0)
                {
                    hasAnyData = true;
                    break;
                }
            }
        }

        if (!hasAnyData)
        {
            return new AppErrorNotFound("Error issue was not found.");
        }

        var detail = AppErrorMerge.MergeDetail(key, fingerprint, window, replicated, partials, coverage, eventLimit);
        if (symbolication is null || !symbolication.IsEnabled || detail.Events.Count == 0)
        {
            return detail;
        }

        var resolvedEvents = new AppErrorEventDetail[detail.Events.Count];
        for (var i = 0; i < detail.Events.Count; i++)
        {
            resolvedEvents[i] = await symbolication.SymbolicateEventAsync(key, detail.Events[i], cancellationToken).ConfigureAwait(false);
        }

        var issue = detail.Issue;
        if (replicated is not null && string.IsNullOrEmpty(replicated.SymbolFingerprint))
        {
            var latest = resolvedEvents[0];
            var anySym = false;
            for (var i = 0; i < latest.Frames.Count; i++)
            {
                if (latest.Frames[i].Symbolicated)
                {
                    anySym = true;
                    break;
                }
            }

            if (anySym)
            {
                var symGroup = ErrorGrouping.ComputeFromFrames(
                    AppErrorWorker.ParseTrigger(latest.Trigger),
                    latest.Type,
                    latest.Message,
                    latest.Frames,
                    latest.Method,
                    latest.RoutePath,
                    latest.Status,
                    latest.ErrorCode);
                _ = await issueStore.UpgradeSymbolInfoAsync(
                    key, fingerprint, symGroup.Fingerprint, symGroup.Title, symGroup.Culprit, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(symGroup.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    await localStore.SaveAliasAsync(key, symGroup.Fingerprint, fingerprint, cancellationToken).ConfigureAwait(false);
                }

                issue = issue with { Title = symGroup.Title, Culprit = symGroup.Culprit };
            }
        }

        return detail with { Issue = issue, Events = resolvedEvents };
    }

    public async ValueTask<(long Recent, long Baseline, long BaselineHours)> ReadClusterSpikeAsync(
        AppKey key, int windowMinutes, CancellationToken cancellationToken)
    {
        var nowSec = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var recentSince = ErrorTrendWindow.Floor(nowSec, ErrorTrendWindow.MinuteStep) - ((Math.Max(1, windowMinutes) - 1) * ErrorTrendWindow.MinuteStep);
        var baselineEnd = ErrorTrendWindow.Floor(nowSec, ErrorTrendWindow.HourStep);
        var baselineSince = baselineEnd - (24 * ErrorTrendWindow.HourStep);

        var listed = discovery.GetPeers();
        var started = timeProvider.GetTimestamp();
        var immediate = listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (listed.Count > 0 && await _fanOut.WaitAsync(AppErrorConfig.PeerTimeout, cancellationToken).ConfigureAwait(false));
        var budget = immediate
            ? AppErrorConfig.PeerTimeout
            : AppErrorConfig.PeerTimeout - timeProvider.GetElapsedTime(started);
        var peerTasks = new List<Task<AppErrorPartialSpikeOutcome>>(listed.Count);
        AppErrorLocalSpikeOutcome localOutcome;
        try
        {
            foreach (var peer in listed)
            {
                if (!string.Equals(peer.Node, config.Node, StringComparison.Ordinal) && fanOut)
                {
                    peerTasks.Add(peers.FetchSpikeAsync(peer, key, recentSince, baselineSince, baselineEnd, budget, cancellationToken).AsTask());
                }
            }

            localOutcome = await localStore.ReadLocalSpikeAsync(key, recentSince, baselineSince, baselineEnd, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        var partials = new List<AppErrorPartialSpikeResponse>(peerTasks.Count + 1);
        if (localOutcome is AppErrorLocalSpike local)
        {
            partials.Add(new AppErrorPartialSpikeResponse(config.Node, config.Region, local.RecentCount, local.BaselineCount, local.BaselineHours));
        }

        for (var i = 0; i < peerTasks.Count; i++)
        {
            if (peerTasks[i].Result is AppErrorPartialSpikeResponse p)
            {
                partials.Add(p);
            }
        }

        return AppErrorMerge.MergeSpikes(partials);
    }

    public async ValueTask<long> ReadClusterIssueCountAsync(
        AppKey key, string fingerprint, CancellationToken cancellationToken)
    {
        var window = new ErrorTrendWindow("24h", false, 0, ErrorTrendWindow.HourStep, ErrorTrendWindow.HourStep);
        var (partials, _, failure) = await FanOutDetailAsync(key, fingerprint, window, 1, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return 0;
        }

        long total = 0;
        for (var i = 0; i < partials.Count; i++)
        {
            if (partials[i].Issue is { } issue)
            {
                total += issue.Count;
            }
        }

        return total;
    }

    private async ValueTask<(List<AppErrorPartialResponse> Partials, AppErrorCoverage Coverage, AppErrorStorageFailure? Failure)> FanOutSummaryAsync(
        AppKey key, ErrorTrendWindow window, string? tenantId, bool askPeers, CancellationToken cancellationToken)
    {
        var listed = discovery.GetPeers();
        var started = timeProvider.GetTimestamp();
        var immediate = askPeers && listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (askPeers && listed.Count > 0 && await _fanOut.WaitAsync(AppErrorConfig.PeerTimeout, cancellationToken).ConfigureAwait(false));
        var budget = immediate
            ? AppErrorConfig.PeerTimeout
            : AppErrorConfig.PeerTimeout - timeProvider.GetElapsedTime(started);
        var peerTasks = new List<Task<PeerSummaryShare>>(listed.Count);
        AppErrorLocalSummaryOutcome localOutcome;
        try
        {
            foreach (var peer in listed)
            {
                if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
                {
                    continue;
                }

                peerTasks.Add(fanOut
                    ? FetchSummaryShareAsync(peer, key, window, budget, tenantId, cancellationToken)
                    : Task.FromResult(new PeerSummaryShare(
                        peer.Node, peer.Region, null,
                        new AppErrorMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), askPeers ? "read fan-out limit reached" : FirstPaint.PendingReason))));
            }

            localOutcome = await localStore.ReadLocalSummaryAsync(key, window, tenantId, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        var (local, localErr) = localOutcome switch
        {
            AppErrorLocalSummary ok => (ok, (AppErrorStorageFailure?)null),
            AppErrorStorageFailure failure => ((AppErrorLocalSummary?)null, failure),
        };
        if (local is null)
        {
            return ([], new AppErrorCoverage(false, [], []), localErr!.Value);
        }
        var partials = new List<AppErrorPartialResponse>(peerTasks.Count + 1) { new(config.Node, config.Region, local.Issues, local.TenantMatches) };
        var nodes = new List<AppErrorNodeCoverage>(peerTasks.Count + 1) { new(config.Node, config.Region) };
        var missing = new List<AppErrorMissingNode>();

        for (var i = 0; i < peerTasks.Count; i++)
        {
            var share = peerTasks[i].Result;
            if (share.Missing is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.Add(new AppErrorNodeCoverage(share.Node, share.Region));
            if (share.Partial is { } p)
            {
                partials.Add(p);
            }
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        return (partials, new AppErrorCoverage(missing.Count == 0, nodes, missing), null);
    }

    private async ValueTask<(List<AppErrorPartialDetailResponse> Partials, AppErrorCoverage Coverage, AppErrorStorageFailure? Failure)> FanOutDetailAsync(
        AppKey key, string fingerprint, ErrorTrendWindow window, int eventLimit, CancellationToken cancellationToken)
    {
        var listed = discovery.GetPeers();
        var started = timeProvider.GetTimestamp();
        var immediate = listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (listed.Count > 0 && await _fanOut.WaitAsync(AppErrorConfig.PeerTimeout, cancellationToken).ConfigureAwait(false));
        var budget = immediate
            ? AppErrorConfig.PeerTimeout
            : AppErrorConfig.PeerTimeout - timeProvider.GetElapsedTime(started);
        var peerTasks = new List<Task<PeerDetailShare>>(listed.Count);
        AppErrorLocalDetailOutcome localOutcome;
        try
        {
            foreach (var peer in listed)
            {
                if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
                {
                    continue;
                }

                peerTasks.Add(fanOut
                    ? FetchDetailShareAsync(peer, key, fingerprint, window, eventLimit, budget, cancellationToken)
                    : Task.FromResult(new PeerDetailShare(
                        peer.Node, peer.Region, null,
                        new AppErrorMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), "read fan-out limit reached"))));
            }

            localOutcome = await localStore.ReadLocalDetailAsync(key, fingerprint, window, eventLimit, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        var (local, localErr) = localOutcome switch
        {
            AppErrorLocalDetail ok => (ok, (AppErrorStorageFailure?)null),
            AppErrorStorageFailure failure => ((AppErrorLocalDetail?)null, failure),
        };
        if (local is null)
        {
            return ([], new AppErrorCoverage(false, [], []), localErr!.Value);
        }
        var partials = new List<AppErrorPartialDetailResponse>(peerTasks.Count + 1)
        {
            new(config.Node, config.Region, local.Issue, local.Events),
        };
        var nodes = new List<AppErrorNodeCoverage>(peerTasks.Count + 1) { new(config.Node, config.Region) };
        var missing = new List<AppErrorMissingNode>();

        for (var i = 0; i < peerTasks.Count; i++)
        {
            var share = peerTasks[i].Result;
            if (share.Missing is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.Add(new AppErrorNodeCoverage(share.Node, share.Region));
            if (share.Partial is { } p)
            {
                partials.Add(p);
            }
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        return (partials, new AppErrorCoverage(missing.Count == 0, nodes, missing), null);
    }

    private async Task<PeerSummaryShare> FetchSummaryShareAsync(
        PeerDescriptor peer, AppKey key, ErrorTrendWindow window, TimeSpan budget, string? tenantId, CancellationToken cancellationToken)
    {
        var outcome = await peers.FetchSummaryAsync(peer, key, window.Range, budget, tenantId, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppErrorPartialResponse { TenantMatches: null } when tenantId is not null =>
                new PeerSummaryShare(peer.Node, peer.Region, null, new AppErrorMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), "Tenant filter unavailable")),
            AppErrorPartialResponse partial => new PeerSummaryShare(peer.Node, peer.Region, partial, null),
            AppErrorPeerUnreachable u => new PeerSummaryShare(peer.Node, peer.Region, null, new AppErrorMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), u.Reason)),
            AppErrorPeerRejected r => new PeerSummaryShare(peer.Node, peer.Region, null, new AppErrorMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), r.Reason)),
        };
    }

    private async Task<PeerDetailShare> FetchDetailShareAsync(
        PeerDescriptor peer, AppKey key, string fingerprint, ErrorTrendWindow window, int limit, TimeSpan budget, CancellationToken cancellationToken)
    {
        var outcome = await peers.FetchDetailAsync(peer, key, fingerprint, window.Range, limit, budget, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppErrorPartialDetailResponse partial => new PeerDetailShare(peer.Node, peer.Region, partial, null),
            AppErrorPeerUnreachable u => new PeerDetailShare(peer.Node, peer.Region, null, new AppErrorMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), u.Reason)),
            AppErrorPeerRejected r => new PeerDetailShare(peer.Node, peer.Region, null, new AppErrorMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), r.Reason)),
        };
    }

    private readonly record struct PeerSummaryShare(string Node, string Region, AppErrorPartialResponse? Partial, AppErrorMissingNode? Missing);

    private readonly record struct PeerDetailShare(string Node, string Region, AppErrorPartialDetailResponse? Partial, AppErrorMissingNode? Missing);
}
