using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Server.Features.Hosting.Fleet;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed partial class AppMetricsPeerClient
{
    public const string ProjectPartialPath = "internal/hosting/metrics/project-partial";

    public async ValueTask<ProjectAppsPartialOutcome> FetchProjectPartialAsync(
        PeerDescriptor peer,
        string projectId,
        AppMetricsWindow window,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var started = _timeProvider.GetTimestamp();
        var gate = _gates.GetOrAdd(peer.Node, static _ => new PeerGate());
        if (gate.Closed)
        {
            if (gate.TryStartProbe(_timeProvider.GetTimestamp()))
            {
                _ = ReopenAsync(peer, gate);
            }

            return new AppMetricsPeerUnreachable(
                peer.Node,
                $"the node failed to answer recently; it is asked again at most every {RetryAfter.TotalSeconds:0} s",
                started);
        }

        var shared = budget < AppMetricsConfig.PeerTimeout;
        using var timeout = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : TimeSpan.Zero, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var table = window.Table == AppMetricsWindow.MinuteTable ? "m" : "h";
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(projectId)}&table={table}&from={window.StartEpoch}&to={window.EndEpoch}&step={window.StepSeconds}");

        try
        {
            await gate.Slots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AppMetricsPeerUnreachable(
                peer.Node,
                $"more than {MaxCallsPerPeer} app metrics reads to the node were waiting",
                started);
        }

        try
        {
            var outcome = await SendProjectPartialAsync(peer, $"{ProjectPartialPath}?{query}", cancellationToken, linked.Token).ConfigureAwait(false);
            var failed = outcome switch
            {
                ProjectAppsPartialResponse => false,
                AppMetricsPeerUnreachable => !shared || !timeout.IsCancellationRequested,
                AppMetricsPeerRejected => false,
            };
            if (failed)
            {
                gate.Close(RetryAt());
            }

            return outcome;
        }
        finally
        {
            gate.Slots.Release();
        }
    }

    private async ValueTask<ProjectAppsPartialOutcome> SendProjectPartialAsync(
        PeerDescriptor peer,
        string path,
        CancellationToken caller,
        CancellationToken deadline)
    {
        var started = _timeProvider.GetTimestamp();
        try
        {
            using var message = Request(peer, path);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, deadline).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new AppMetricsPeerRejected(
                    peer.Node,
                    (int)response.StatusCode,
                    $"the peer answered {(int)response.StatusCode}",
                    started);
            }

            var body = await response.Content.ReadFromJsonAsync<ProjectAppsPartialResponse>(ServerJson.Options, deadline).ConfigureAwait(false);
            return body is null
                ? new AppMetricsPeerRejected(peer.Node, (int)response.StatusCode, "the peer sent an empty body", started)
                : body;
        }
        catch (HttpRequestException ex)
        {
            return new AppMetricsPeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return new AppMetricsPeerUnreachable(peer.Node, "the peer did not answer in time", started);
        }
        catch (JsonException ex)
        {
            return new AppMetricsPeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new AppMetricsPeerUnreachable(peer.Node, ex.Message, started);
        }
    }
}
