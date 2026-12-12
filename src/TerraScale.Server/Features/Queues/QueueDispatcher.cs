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

public sealed class QueueAuthority
{
    public static readonly TimeSpan StartupSyncWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan RequestReadyWait = TimeSpan.FromSeconds(3);

    private readonly ServerConfig _server;
    private readonly PeerDiscovery _discovery;
    private readonly TimeProvider _timeProvider;
    private readonly DateTimeOffset _startedAt;
    private readonly string? _configured;
    private int _settled;

    public QueueAuthority(ServerConfig server, PeerDiscovery discovery, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _server = server;
        _discovery = discovery;
        _timeProvider = timeProvider;
        _startedAt = timeProvider.GetUtcNow();
        _configured = Environment.GetEnvironmentVariable("TS_QUEUE_WRITER_NODE")?.Trim();
        EnsureValid();
    }

    public string? Writer => _configured is { Length: > 0 } ? _configured : _discovery.IsConfigured ? null : _server.Node;

    public bool Local => string.Equals(Writer, _server.Node, StringComparison.Ordinal);

    public bool IsReady
    {
        get
        {
            if (!Local)
            {
                return false;
            }

            if (!_discovery.IsConfigured)
            {
                return true;
            }

            if (Volatile.Read(ref _settled) != 0)
            {
                return true;
            }

            if (_discovery.HasFinishedSystemSyncWithEveryPeer()
                || _timeProvider.GetUtcNow() - _startedAt >= StartupSyncWait)
            {
                Volatile.Write(ref _settled, 1);
                return true;
            }

            return false;
        }
    }

    public void EnsureValid()
    {
        if (_configured is not { Length: > 0 })
        {
            return;
        }

        if (string.Equals(_configured, _server.Node, StringComparison.Ordinal))
        {
            return;
        }

        if (!_discovery.IsConfigured)
        {
            throw new InvalidOperationException(
                $"TS_QUEUE_WRITER_NODE '{_configured}' does not match local node '{_server.Node}' when clustering is not configured.");
        }

        if (_discovery.Find(_configured) is null)
        {
            throw new InvalidOperationException(
                $"TS_QUEUE_WRITER_NODE '{_configured}' does not match local node '{_server.Node}' or any configured peer.");
        }
    }

    public async ValueTask<bool> WaitReadyAsync(CancellationToken ct)
    {
        if (IsReady)
        {
            return true;
        }

        if (!Local)
        {
            return false;
        }

        var deadline = _timeProvider.GetUtcNow() + RequestReadyWait;
        while (!IsReady && _timeProvider.GetUtcNow() < deadline)
        {
            await Task.Delay(ReadyPollInterval, _timeProvider, ct);
        }

        return IsReady;
    }
}

public sealed class QueueDispatcher(
    QueueStore store,
    QueueAuthority authority,
    ProjectMail mail,
    SystemStore system,
    ServerConfig server,
    PeerDiscovery peers,
    ReplicationConfig replication,
    ReplicationCoordinator coordinator,
    TimeProvider timeProvider) : IDisposable
{
    internal const string PeerPath = "/internal/queues/dispatch";
    private static readonly TimeSpan ForwardTimeout = TimeSpan.FromSeconds(15);

    private readonly record struct EnqueueCommand(string ProjectId, string Queue, EnqueueJobRequest Request);
    private readonly record struct LeaseCommand(string ProjectId, string Queue, LeaseJobRequest Request);
    private readonly record struct CompleteCommand(string ProjectId, string Queue, string Id, CompleteJobRequest Request);
    private readonly record struct ReleaseCommand(string ProjectId, string Queue, string Id, ReleaseJobRequest Request);
    private readonly record struct CancelCommand(string ProjectId, string Queue, string Id);
    private readonly record struct GetCommand(string ProjectId, string Queue, string Id);
    private readonly record struct EmailCommand(string ProjectId, ProjectEmailRequest Request);

    private readonly union QueueCommand(
        EnqueueCommand,
        LeaseCommand,
        CompleteCommand,
        ReleaseCommand,
        CancelCommand,
        GetCommand,
        EmailCommand,
        QueueFailure);

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        EnableMultipleHttp2Connections = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(3),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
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
        var decoded = Decode(command);
        if (decoded is QueueFailure invalid)
        {
            return RequestAuth.ErrorResult(invalid.Status, invalid.Code, invalid.Message);
        }

        QueueOutcome result;
        if (authority.Local)
        {
            result = await authority.WaitReadyAsync(ct)
                ? await ExecuteAsync(decoded, owner, ct)
                : Unavailable();
        }
        else
        {
            result = await ForwardAsync(command, decoded is LeaseCommand, ct);
        }

        return result switch
        {
            QueueJob job => Results.Json(job, ServerJson.Options),
            JobLease lease => Results.Json(lease, ServerJson.Options),
            QueueFailure failed => RequestAuth.ErrorResult(failed.Status, failed.Code, failed.Message),
        };
    }

    internal async ValueTask<IResult> ReceiveAsync(JobCommand command, string fromNode, CancellationToken ct)
    {
        if (!authority.Local || string.IsNullOrEmpty(command.ProjectId))
        {
            return Results.Json(Unavailable(), ServerJson.Options, statusCode: 503);
        }

        var decoded = Decode(command);
        if (decoded is QueueFailure invalid)
        {
            return Results.Json(invalid, ServerJson.Options, statusCode: invalid.Status);
        }

        if (!await authority.WaitReadyAsync(ct))
        {
            return Results.Json(Unavailable(), ServerJson.Options, statusCode: 503);
        }

        var initialLookup = await system.GetProjectAsync(command.ProjectId, ct);
        var lookup = initialLookup is SystemNotFound && fromNode.Length > 0 && await coordinator.PullSystemFromPeerAsync(fromNode, ct)
            ? await system.GetProjectAsync(command.ProjectId, ct)
            : initialLookup;

        QueueOutcome result = lookup switch
        {
            ProjectInfo project => await ExecuteAsync(decoded, project.OwnerId, ct),
            SystemNotFound => new QueueFailure(404, "not_found", "Project not found."),
            SystemStorageError => Unavailable(),
        };
        return result switch
        {
            QueueJob job => Results.Json(job, ServerJson.Options),
            JobLease lease => Results.Json(lease, ServerJson.Options),
            QueueFailure error => Results.Json(error, ServerJson.Options, statusCode: error.Status),
        };
    }

    private ValueTask<QueueOutcome> ExecuteAsync(QueueCommand command, string owner, CancellationToken ct) =>
        command switch
        {
            EmailCommand email => mail.EnqueueAsync(email.ProjectId, owner, email.Request, ct),
            EnqueueCommand enqueue => store.EnqueueAsync(enqueue.ProjectId, owner, enqueue.Queue, enqueue.Request, ct),
            LeaseCommand lease => store.LeaseAsync(lease.ProjectId, lease.Queue, lease.Request, ct),
            CompleteCommand complete => store.CompleteAsync(complete.ProjectId, complete.Queue, complete.Id, complete.Request, ct),
            ReleaseCommand release => store.ReleaseAsync(release.ProjectId, release.Queue, release.Id, release.Request, ct),
            CancelCommand cancel => store.CancelAsync(cancel.ProjectId, cancel.Queue, cancel.Id, ct),
            GetCommand get => store.GetAsync(get.ProjectId, get.Queue, get.Id, ct),
            QueueFailure failure => ValueTask.FromResult<QueueOutcome>(failure),
        };

    private static QueueCommand Decode(JobCommand command)
    {
        var actions = (command.Email is not null ? 1 : 0)
            + (command.Enqueue is not null ? 1 : 0)
            + (command.Lease is not null ? 1 : 0)
            + (command.Complete is not null ? 1 : 0)
            + (command.Release is not null ? 1 : 0)
            + (command.Cancel ? 1 : 0);
        if (actions > 1)
        {
            return new QueueFailure(400, "invalid_job", "Specify a single queue operation.");
        }

        if (command.Email is { } email)
        {
            return ProjectMail.ValidateRequest(email) is { } emailError
                ? emailError
                : new EmailCommand(command.ProjectId, email);
        }

        var queue = command.Queue;
        if (!QueueStore.ValidQueue(queue)
            || (queue.Equals(ProjectMail.Queue, StringComparison.OrdinalIgnoreCase)
                && (command.Enqueue is not null || command.Lease is not null || command.Complete is not null || command.Release is not null)))
        {
            return new QueueFailure(400, "invalid_queue", "Choose a valid queue name.");
        }

        if (command.Enqueue is { } enqueue)
        {
            if (!QueueStore.ValidKey(enqueue.Key) || enqueue.DelaySeconds is < 0 or > QueueStore.MaxDelaySeconds)
            {
                return new QueueFailure(400, "invalid_job", "Choose a queue, an idempotency key of 1–128 characters and a delay of 0–2592000 seconds.");
            }

            if (!QueueStore.ValidPayload(enqueue.Payload))
            {
                return new QueueFailure(400, "invalid_job", "Provide a non-null JSON payload of at most 16384 bytes and 32 levels.");
            }

            return new EnqueueCommand(command.ProjectId, queue, enqueue);
        }

        if (command.Lease is { } lease)
        {
            return lease.Seconds is < 1 or > QueueStore.MaxLeaseSeconds
                ? new QueueFailure(400, "invalid_job", "Choose a queue and a lease of 1–900 seconds.")
                : new LeaseCommand(command.ProjectId, queue, lease);
        }

        if (command.Id is not { Length: > 0 } id)
        {
            return new QueueFailure(400, "invalid_job", "A job id is required.");
        }

        if (command.Complete is { } complete)
        {
            return !QueueStore.ValidHash(complete.Receipt)
                ? new QueueFailure(400, "invalid_job", "Provide a lease receipt and a delay of 0–2592000 seconds.")
                : new CompleteCommand(command.ProjectId, queue, id, complete);
        }

        if (command.Release is { } release)
        {
            return !QueueStore.ValidHash(release.Receipt) || release.DelaySeconds is < 0 or > QueueStore.MaxDelaySeconds
                ? new QueueFailure(400, "invalid_job", "Provide a lease receipt and a delay of 0–2592000 seconds.")
                : new ReleaseCommand(command.ProjectId, queue, id, release);
        }

        return command.Cancel
            ? new CancelCommand(command.ProjectId, queue, id)
            : new GetCommand(command.ProjectId, queue, id);
    }

    private async ValueTask<QueueOutcome> ForwardAsync(JobCommand command, bool expectLease, CancellationToken ct)
    {
        if (authority.Writer is not { } writer || peers.Find(writer) is not { } peer)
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

        using var timeout = new CancellationTokenSource(ForwardTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var started = timeProvider.GetTimestamp();
        try
        {
            using var response = await _http.SendAsync(request, linked.Token);
            peers.RecordSuccess(writer);
            var payload = await response.Content.ReadAsByteArrayAsync(linked.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var failure = JsonSerializer.Deserialize<QueueFailure>(payload, ServerJson.Options);
                return failure is not null && failure.Code is { Length: > 0 } && failure.Status == (int)response.StatusCode
                    ? failure
                    : Unavailable();
            }

            if (expectLease)
            {
                return JsonSerializer.Deserialize<JobLease>(payload, ServerJson.Options) is { } lease ? lease : Unavailable();
            }

            return JsonSerializer.Deserialize<QueueJob>(payload, ServerJson.Options) is { Id.Length: > 0 } job ? job : Unavailable();
        }
        catch (JsonException)
        {
            return Unavailable();
        }
        catch (Exception error) when (error is HttpRequestException or IOException
            || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            peers.RecordFailure(writer, error.Message, started);
            return Unavailable();
        }
    }

    private static QueueFailure Unavailable() => new(503, "queue_unavailable",
        "The queue writer could not confirm the operation. Check job status before retrying.");
}
