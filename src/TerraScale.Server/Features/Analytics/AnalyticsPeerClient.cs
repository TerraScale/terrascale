using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed record AnalyticsPartialBucket(long Bucket, long[] Values);

public sealed record AnalyticsPartialGroup(string Group, long[] Values);

public sealed record AnalyticsPartialResponse(
    string Node,
    string Region,
    IReadOnlyList<AnalyticsPartialBucket> Series,
    IReadOnlyList<AnalyticsPartialGroup> Endpoints);

public readonly union AnalyticsPartialOutcome(AnalyticsPartialResponse, PeerUnreachable, PeerRejected);

public sealed class AnalyticsPeerClient : IDisposable
{
    public const string PartialPath = "internal/analytics/partial";

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly TimeProvider _timeProvider;

    public AnalyticsPeerClient(ReplicationConfig replication, TimeProvider timeProvider)
    {
        _replication = replication;
        _timeProvider = timeProvider;
        _http = new HttpClient(
            new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = AnalyticsConfig.PeerTimeout,
            },
            disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public async ValueTask<AnalyticsPartialOutcome> FetchAsync(
        PeerDescriptor peer,
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        using var timeout = new CancellationTokenSource(AnalyticsConfig.PeerTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var query = string.Create(
            CultureInfo.InvariantCulture,
            $"project={Uri.EscapeDataString(projectId)}&table={(window.Table == AnalyticsWindow.MinuteTable ? "m" : "h")}&from={window.StartEpoch}&to={window.EndEpoch}&step={window.StepSeconds}");
        if (database is not null)
        {
            query += "&database=" + Uri.EscapeDataString(database);
        }

        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"{peer.Url}/{PartialPath}?{query}", UriKind.Absolute));
            message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new PeerRejected(peer.Node, (int)response.StatusCode, response.StatusCode == HttpStatusCode.NotFound
                    ? "the peer does not serve cluster analytics (older build)"
                    : $"the peer answered {(int)response.StatusCode}");
            }

            var body = await response.Content.ReadFromJsonAsync<AnalyticsPartialResponse>(ServerJson.Options, linked.Token);
            return body is null ? new PeerRejected(peer.Node, (int)response.StatusCode, "the peer sent an empty body") : body;
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, "the peer did not answer in time");
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
    }

    public void Dispose() => _http.Dispose();
}
