using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.History;

public sealed record HistoryPeerMissing(string Node, string Reason);

public readonly union HistoryPeerOutcome(HistoryPeerResponse, HistoryPeerMissing);

public readonly union PeerReply<T>(T, HistoryPeerMissing);

public sealed class HistoryPeerClient : IDisposable
{
    public const string Path = "internal/functions/history";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private readonly HttpClient http;
    private readonly ReplicationConfig replication;
    private readonly ServerConfig server;
    private readonly TimeProvider time;

    public HistoryPeerClient(ReplicationConfig replication, ServerConfig server, TimeProvider time)
    {
        this.replication = replication;
        this.server = server;
        this.time = time;
        http = new HttpClient(
            new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = Timeout,
                MaxConnectionsPerServer = 32,
            },
            disposeHandler: true)
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
    }

    public async Task<HistoryPeerOutcome> AskAsync(PeerDescriptor peer, HistoryPeerRequest request, CancellationToken cancellationToken) =>
        await SendAsync<HistoryPeerRequest, HistoryPeerResponse>(peer, Path, request, cancellationToken) switch
        {
            HistoryPeerResponse body => body,
            HistoryPeerMissing missing => missing,
        };

    public async Task<PeerReply<TResponse>> SendAsync<TRequest, TResponse>(PeerDescriptor peer, string path, TRequest request, CancellationToken cancellationToken)
        where TResponse : class
    {
        ArgumentNullException.ThrowIfNull(peer);
        using var timeout = new CancellationTokenSource(Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"{peer.Url}/{path}", UriKind.Absolute))
            {
                Content = JsonContent.Create(request, options: ServerJson.Options),
            };
            message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, replication.PeerSecretValue);
            message.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, server.Node);
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new HistoryPeerMissing(peer.Node, response.StatusCode == HttpStatusCode.NotFound
                    ? "the node does not serve functions"
                    : $"the node answered {(int)response.StatusCode}");
            }

            return await response.Content.ReadFromJsonAsync<TResponse>(ServerJson.Options, linked.Token) is { } body
                ? body
                : new HistoryPeerMissing(peer.Node, "the node sent an empty answer");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new HistoryPeerMissing(peer.Node, "the node did not answer in time");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
        {
            return new HistoryPeerMissing(peer.Node, "the node could not be reached");
        }
    }

    public void Dispose() => http.Dispose();
}

public sealed class FunctionHistoryPeerEndpoint(PeerAuth peerAuth, HistoryStore store, ServerConfig server) : Endpoint<HistoryPeerRequest, IResult>
{
    public override void Configure()
    {
        Post("/" + HistoryPeerClient.Path);
        AuthenticateInHandler();
        Tags("Functions");
        Metadata(new ExcludeFromDescriptionAttribute(), Api.FunctionsRoute.Instance);
        Produces<HistoryPeerResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(HistoryPeerRequest req, CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ServeAsync(req, cancellationToken),
        };

    private async ValueTask<IResult> ServeAsync(HistoryPeerRequest? request, CancellationToken cancellationToken)
    {
        if (request is null || !Identifiers.IsValidDocumentId(request.ProjectId) || !FunctionNames.IsFunction(request.Function))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "A project and a function are required.");
        }

        var empty = new HistoryPeerResponse(server.Node, null, null, null, null, null);
        var limit = Math.Clamp(request.Limit, 1, 201);
        var answer = request.Op switch
        {
            "list" => empty with { Items = await store.ListAsync(request.ProjectId, request.Function, request.Filter ?? Empty, request.Before, request.BeforeId, limit, cancellationToken) },
            "get" when request.InvocationId is { } id => empty with { Detail = await store.GetAsync(request.ProjectId, request.Function, id, cancellationToken) },
            "logs" => empty with { Logs = await store.LogsAsync(request.ProjectId, request.Function, request.AfterSeq, request.Since, cancellationToken) },
            "counts" when request.Since is { } since => empty with { Counts = await store.CountsAsync(request.ProjectId, request.Function, since, cancellationToken) },
            "issues" => empty with { Issues = await store.IssuesAsync(request.ProjectId, request.Function, cancellationToken) },
            _ => null,
        };
        return answer is null
            ? PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Unknown history operation.")
            : Results.Json(answer, ServerJson.Options);
    }

    private static readonly HistoryFilter Empty = new(null, null, null, null, null, null, null);
}
