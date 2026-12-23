using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed partial class ProjectAuthorityClient : IDisposable
{
    public const string CommandPath = "internal/projects/authority";
    public const string AuthorityNodePath = "internal/projects/authority-node";
    public const string FencePath = "internal/projects/fence";

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FenceTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ReplicationConfig _replication;
    private readonly ReplicationCoordinator _coordinator;
    private readonly TimeProvider _time;
    private readonly ILogger<ProjectAuthorityClient> _logger;

    public ProjectAuthorityClient(ReplicationConfig replication, ReplicationCoordinator coordinator, TimeProvider time, ILogger<ProjectAuthorityClient> logger)
    {
        _replication = replication;
        _coordinator = coordinator;
        _time = time;
        _logger = logger;
        _http = new HttpClient(
            new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                UseCookies = false,
                EnableMultipleHttp2Connections = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(3),
            },
            disposeHandler: true)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public void Dispose() => _http.Dispose();

    public async ValueTask<ProjectAuthorityReply> SendAsync(PeerDescriptor authority, ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(command);
        var reply = await PostAsync<ProjectAuthorityCommand, ProjectAuthorityReply>(authority, CommandPath, command, _replication.RpcTimeout + FenceTimeout + FenceTimeout, cancellationToken)
            ?? new ProjectAuthorityReply(StatusCodes.Status503ServiceUnavailable, ProjectAuthority.UnavailableCode,
                "The server that decides project ownership is briefly unavailable. Retry the same request in a few seconds; nothing was changed.", Retryable: true);
        if (reply.Status < StatusCodes.Status300MultipleChoices && !await _coordinator.PullSystemFromPeerAsync(authority.Node, cancellationToken))
        {
            LogCatchUpPending(_logger, command.Kind, authority.Node);
        }

        return reply;
    }

    public async ValueTask<ProjectAuthorityNodeReply?> AuthorityOfAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peer);
        using var timeout = new CancellationTokenSource(ProbeTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var request = Request(HttpMethod.Get, peer, AuthorityNodePath);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<ProjectAuthorityNodeReply>(ServerJson.Options, linked.Token)
                : new ProjectAuthorityNodeReply(null, response.StatusCode == System.Net.HttpStatusCode.NotFound ? ProjectAuthorityCapability.Absent : "none", peer.Node);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(_logger, AuthorityNodePath, peer.Node, ex.Message);
            return null;
        }
    }

    public ValueTask<FenceReply?> FenceAsync(PeerDescriptor peer, FenceRequest request, CancellationToken cancellationToken) =>
        PostAsync<FenceRequest, FenceReply>(peer, FencePath, request, FenceTimeout, cancellationToken);

    private async ValueTask<TReply?> PostAsync<TBody, TReply>(PeerDescriptor peer, string path, TBody body, TimeSpan limit, CancellationToken cancellationToken)
        where TReply : class
    {
        using var timeout = new CancellationTokenSource(limit, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var request = Request(HttpMethod.Post, peer, path);
            request.Content = JsonContent.Create(body, options: ServerJson.Options);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                LogRejected(_logger, path, peer.Node, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<TReply>(ServerJson.Options, linked.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(_logger, path, peer.Node, ex.Message);
            return null;
        }
    }

    private HttpRequestMessage Request(HttpMethod method, PeerDescriptor peer, string path)
    {
        var request = new HttpRequestMessage(method, new Uri($"{peer.Url}/{path}", UriKind.Absolute));
        request.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
        request.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _replication.NodeId);
        return request;
    }

    [LoggerMessage(EventId = 8311, Level = LogLevel.Warning, Message = "Project authority call {Path} could not reach {Node}: {Reason}")]
    private static partial void LogUnreachable(ILogger logger, string path, string node, string reason);

    [LoggerMessage(EventId = 8312, Level = LogLevel.Warning, Message = "Peer {Node} answered {StatusCode} to {Path}")]
    private static partial void LogRejected(ILogger logger, string path, string node, int statusCode);

    [LoggerMessage(EventId = 8313, Level = LogLevel.Information, Message = "Project command {Kind} committed on authority {Node}; local catch-up continues in the background")]
    private static partial void LogCatchUpPending(ILogger logger, string kind, string node);
}
