using System.Net;
using System.Text.Json;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed record JobCommand(
    string ProjectId,
    string Queue,
    string? Id = null,
    EnqueueJobRequest? Enqueue = null,
    LeaseJobRequest? Lease = null,
    CompleteJobRequest? Complete = null,
    ReleaseJobRequest? Release = null,
    bool Cancel = false,
    ProjectEmailRequest? Email = null);

public sealed class QueueAuthority(ServerConfig server, PeerDiscovery discovery)
{
    private readonly string? _configured = Environment.GetEnvironmentVariable("TS_QUEUE_WRITER_NODE")?.Trim();

    public string? Writer => _configured is { Length: > 0 } ? _configured : discovery.IsConfigured ? null : server.Node;
    public bool Local => Writer == server.Node;
}

public sealed class QueueDispatcher(
    QueueStore store,
    QueueAuthority authority,
    ProjectMail mail,
    SystemStore system,
    ServerConfig server,
    PeerDiscovery peers,
    ReplicationConfig replication) : IDisposable
{
    internal const string PeerPath = "/internal/queues/dispatch";
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(3),
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 256 * 1024,
    };

    public void Dispose() => _http.Dispose();

    internal async ValueTask<IResult> HandleAsync(HttpContext context, RequestAuth auth, JobCommand command, CancellationToken ct)
    {
        var allowed = await auth.AuthorizeProjectAsync(context, DatabaseAccess.RouteValue(context, "projectId"), ct);
        return allowed switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await DispatchAsync(command with { ProjectId = granted.Project.Id }, granted.Project.OwnerId, ct),
        };
    }

    private async ValueTask<IResult> DispatchAsync(JobCommand command, string owner, CancellationToken ct)
    {
        if (command.Enqueue is { } enqueue && !QueueStore.ValidPayload(enqueue.Payload))
        {
            return RequestAuth.ErrorResult(400, "invalid_job", "Provide a non-null JSON payload of at most 16384 bytes and 32 levels.");
        }
        var result = authority.Local
            ? await ExecuteAsync(command, owner, ct)
            : await ForwardAsync(command, ct);
        return result switch
        {
            QueueJob job => Results.Json(job, ServerJson.Options),
            JobLease lease => Results.Json(lease, ServerJson.Options),
            QueueFailure failed => RequestAuth.ErrorResult(failed.Status, failed.Code, failed.Message),
        };
    }

    internal async ValueTask<IResult> ReceiveAsync(JobCommand command, CancellationToken ct)
    {
        if (!authority.Local || string.IsNullOrEmpty(command.ProjectId))
        {
            return Results.Json(Unavailable(), ServerJson.Options, statusCode: 503);
        }
        QueueOutcome result = await system.GetProjectAsync(command.ProjectId, ct) switch
        {
            ProjectInfo project => await ExecuteAsync(command, project.OwnerId, ct),
            SystemNotFound or SystemStorageError => Unavailable(),
        };
        return result switch
        {
            QueueJob job => Results.Json(job, ServerJson.Options),
            JobLease lease => Results.Json(lease, ServerJson.Options),
            QueueFailure error => Results.Json(error, ServerJson.Options, statusCode: error.Status),
        };
    }

    private ValueTask<QueueOutcome> ExecuteAsync(JobCommand command, string owner, CancellationToken ct)
    {
        var project = command.ProjectId;
        var queue = command.Queue;
        if (command.Email is { } email)
        {
            return mail.EnqueueAsync(project, owner, email, ct);
        }

        if (!QueueStore.ValidQueue(queue) || (queue.Equals(ProjectMail.Queue, StringComparison.OrdinalIgnoreCase)
            && (command.Enqueue is not null || command.Lease is not null || command.Complete is not null || command.Release is not null)))
        {
            return ValueTask.FromResult<QueueOutcome>(new QueueFailure(400, "invalid_queue", "Choose a valid queue name."));
        }

        if (command.Enqueue is { } enqueue)
        {
            return store.EnqueueAsync(project, owner, queue, enqueue, ct);
        }

        if (command.Lease is { } lease)
        {
            return store.LeaseAsync(project, queue, lease, ct);
        }

        if (command.Id is not { Length: > 0 } id)
        {
            return ValueTask.FromResult<QueueOutcome>(new QueueFailure(400, "invalid_job", "A job id is required."));
        }
        if (command.Complete is { } complete)
        {
            return store.CompleteAsync(project, queue, id, complete, ct);
        }
        if (command.Release is { } release)
        {
            return store.ReleaseAsync(project, queue, id, release, ct);
        }
        return command.Cancel
            ? store.CancelAsync(project, queue, id, ct)
            : store.GetAsync(project, queue, id, ct);
    }

    private async ValueTask<QueueOutcome> ForwardAsync(JobCommand command, CancellationToken ct)
    {
        if (authority.Writer is not { } writer || peers.Find(writer) is not { } peer || !peers.IsReachable(writer))
        {
            return Unavailable();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, peer.Url + PeerPath)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = JsonContent.Create(command, options: ServerJson.Options),
        };
        request.Headers.Add(PeerAuth.HeaderName, replication.PeerSecretValue);
        request.Headers.Add(PeerAuth.NodeHeaderName, server.Node);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            var payload = await response.Content.ReadAsByteArrayAsync(ct);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var failure = JsonSerializer.Deserialize<QueueFailure>(payload, ServerJson.Options);
                return failure is not null && failure.Code is { Length: > 0 } && failure.Status == (int)response.StatusCode
                    ? failure : Unavailable();
            }
            if (command.Lease is not null)
            {
                return JsonSerializer.Deserialize<JobLease>(payload, ServerJson.Options) is { } lease ? lease : Unavailable();
            }
            return JsonSerializer.Deserialize<QueueJob>(payload, ServerJson.Options) is { Id.Length: > 0 } job ? job : Unavailable();
        }
        catch (Exception error) when (error is JsonException or HttpRequestException or IOException
            || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Unavailable();
        }
    }

    private static QueueFailure Unavailable() => new(503, "queue_unavailable",
        "The queue writer could not confirm the operation. Check job status before retrying.");
}
