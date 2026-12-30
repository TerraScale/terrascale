using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge.Live;
using TerraScale.Server.Features.Hosting.Metrics;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Hosting.Fleet;

internal sealed class ProjectAppsMetricsCluster(
    AppMetricsConfig config,
    AppMetricsStore store,
    AppFleetCatalog catalog,
    PeerDiscovery discovery,
    AppMetricsPeerClient peers,
    TimeProvider timeProvider,
    AppLiveHub? liveHub = null) : IDisposable
{
    public const int MaxConcurrentReads = 16;

    private const int MaxPainted = 256;

    private readonly SemaphoreSlim _fanOut = new(MaxConcurrentReads, MaxConcurrentReads);
    private readonly FirstPaintCache<(string ProjectId, string? Range), ProjectAppsMetricsQueryOutcome> _painted =
        new(timeProvider, MaxPainted, static outcome => outcome is ProjectAppsMetricsResponse);

    public void Dispose() => _fanOut.Dispose();

    public async ValueTask<FirstPainted<ProjectAppsMetricsQueryOutcome>> ReadAsync(
        string projectId,
        string? range,
        bool firstPaint,
        CancellationToken cancellationToken)
    {
        if (firstPaint)
        {
            return await _painted.PaintAsync(
                (projectId, range),
                token => QueryAsync(projectId, range, askPeers: true, token),
                token => QueryAsync(projectId, range, askPeers: false, token),
                cancellationToken).ConfigureAwait(false);
        }

        var current = await QueryAsync(projectId, range, askPeers: true, cancellationToken).ConfigureAwait(false);
        _painted.Remember((projectId, range), current);
        return new FirstPainted<ProjectAppsMetricsQueryOutcome>(current, false);
    }

    private ValueTask<ProjectAppsMetricsQueryOutcome> QueryAsync(
        string projectId,
        string? range,
        bool askPeers,
        CancellationToken cancellationToken) =>
        AppFleetWindows.ResolveProjectRange(range, timeProvider.GetUtcNow()) switch
        {
            AppMetricsInvalidRange invalid => ValueTask.FromResult<ProjectAppsMetricsQueryOutcome>(invalid),
            AppMetricsWindow window => ReadWindowAsync(projectId, window, askPeers, cancellationToken),
        };

    private async ValueTask<ProjectAppsMetricsQueryOutcome> ReadWindowAsync(
        string projectId,
        AppMetricsWindow window,
        bool askPeers,
        CancellationToken cancellationToken)
    {
        var snapshot = await catalog.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var projectApps = snapshot.ByProject.TryGetValue(projectId, out var list) ? list : [];

        var listed = discovery.GetPeers();
        var started = timeProvider.GetTimestamp();
        var immediate = askPeers && listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (askPeers && listed.Count > 0 && await _fanOut.WaitAsync(AppMetricsConfig.PeerTimeout, cancellationToken).ConfigureAwait(false));
        var budget = immediate
            ? AppMetricsConfig.PeerTimeout
            : AppMetricsConfig.PeerTimeout - timeProvider.GetElapsedTime(started);
        var peerTasks = new List<Task<PeerShare>>(listed.Count);
        ProjectLocalMetricsOutcome localOutcome;
        try
        {
            foreach (var peer in listed)
            {
                if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
                {
                    continue;
                }

                peerTasks.Add(fanOut
                    ? FetchPeerShareAsync(peer, projectId, window, budget, cancellationToken)
                    : Task.FromResult(new PeerShare(
                        peer.Node,
                        peer.Region,
                        null,
                        new AppMetricsMissingNode(
                            peer.Node,
                            peer.Region,
                            DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch),
                            askPeers ? "read fan-out limit reached" : FirstPaint.PendingReason))));
            }

            localOutcome = await store.ReadProjectLocalAsync(projectId, window, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        if (localOutcome is AppMetricsStorageFailure failure)
        {
            return failure;
        }

        var local = localOutcome is ProjectLocalMetricsData data ? data : new ProjectLocalMetricsData();
        EnrichLocalLiveStreams(local, projectApps);

        var partials = new List<ProjectAppsPartialResponse>(peerTasks.Count + 1)
        {
            local.ToPartial(config.Node, config.Region),
        };
        var nodes = new List<AppMetricsNodeCoverage>(peerTasks.Count + 1)
        {
            new(config.Node, config.Region),
        };
        var missing = new List<AppMetricsMissingNode>();
        foreach (var task in peerTasks)
        {
            var share = task.Result;
            if (share.Missing is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.Add(new AppMetricsNodeCoverage(share.Node, share.Region));
            if (share.Partial is { } partial)
            {
                partials.Add(partial);
            }
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        var coverage = new AppMetricsCoverage(missing.Count == 0, nodes, missing);
        return ProjectAppsMetricsMerge.Merge(projectId, window, projectApps, partials, coverage);
    }

    private void EnrichLocalLiveStreams(ProjectLocalMetricsData local, HostingFleetApp[] projectApps)
    {
        if (liveHub is null || projectApps.Length == 0)
        {
            return;
        }

        for (var i = 0; i < projectApps.Length; i++)
        {
            var app = projectApps[i];
            var liveStreams = liveHub.ActiveStreamsForApp(new AppKey(app.ProjectId, app.Name));
            if (liveStreams <= 0)
            {
                continue;
            }

            var current = local.Gauges.GetValueOrDefault(app.Name);
            if (liveStreams > current.Streams)
            {
                local.ActiveStreams += liveStreams - current.Streams;
                local.Gauges[app.Name] = (liveStreams, current.Sockets);
            }
        }
    }

    private async Task<PeerShare> FetchPeerShareAsync(
        PeerDescriptor peer,
        string projectId,
        AppMetricsWindow window,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var outcome = await peers.FetchProjectPartialAsync(peer, projectId, window, budget, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            ProjectAppsPartialResponse partial => new PeerShare(peer.Node, peer.Region, partial, null),
            AppMetricsPeerUnreachable unreachable => new PeerShare(
                peer.Node,
                peer.Region,
                null,
                new AppMetricsMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), unreachable.Reason)),
            AppMetricsPeerRejected rejected => new PeerShare(
                peer.Node,
                peer.Region,
                null,
                new AppMetricsMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), rejected.Reason)),
        };
    }

    private readonly record struct PeerShare(
        string Node,
        string Region,
        ProjectAppsPartialResponse? Partial,
        AppMetricsMissingNode? Missing);
}
