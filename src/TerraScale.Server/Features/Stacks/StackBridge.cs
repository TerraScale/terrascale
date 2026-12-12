using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Stacks;

public readonly union StackResult(StackInfo, StackList, DeletedResponse, HostingError);
internal readonly union StackDeletionCheck(bool, HostingError);

public sealed partial class StackBridge : IDisposable
{
    internal const int MaxDeployBodyBytes = 256 * 1024;
    internal const int MaxRollbackBodyBytes = 1024;
    private const int MaxProblemMessageLength = 512;
    private const int CheckProjectsConcurrency = 4;
    private static readonly TimeSpan GetRetryDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan CheckProjectsDeadline = TimeSpan.FromSeconds(30);

    private sealed record Problem(string? Code, string? Message);

    private readonly HttpClient? _client;
    private readonly bool _localDev;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StackBridge> _logger;

    public StackBridge(ServerConfig config, TimeProvider timeProvider, ILogger<StackBridge> logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _localDev = config.IsLocalDev;
        _timeProvider = timeProvider;
        _logger = logger;

        var enabledRaw = Environment.GetEnvironmentVariable("TS_COMPUTE_ENABLED")?.Trim();
        var enabledExplicitTrue = enabledRaw switch
        {
            null or "" => false,
            _ when string.Equals(enabledRaw, "true", StringComparison.OrdinalIgnoreCase) => true,
            _ when string.Equals(enabledRaw, "false", StringComparison.OrdinalIgnoreCase) => false,
            _ => throw new InvalidOperationException($"TS_COMPUTE_ENABLED must be 'true' or 'false', not '{enabledRaw}'."),
        };
        var enabledExplicitFalse = string.Equals(enabledRaw, "false", StringComparison.OrdinalIgnoreCase);

        var rawUrl = Environment.GetEnvironmentVariable("TS_COMPUTE_URL");
        var rawKey = Environment.GetEnvironmentVariable("TS_COMPUTE_KEY");
        var rawKeyFile = Environment.GetEnvironmentVariable("TS_COMPUTE_KEY_FILE");
        var hasUrl = rawUrl is { Length: > 0 };
        var hasKey = rawKey is { Length: > 0 } || rawKeyFile is { Length: > 0 };

        if (enabledExplicitFalse)
        {
            if (hasUrl || hasKey)
            {
                throw new InvalidOperationException("TS_COMPUTE_ENABLED=false cannot be combined with TS_COMPUTE_URL, TS_COMPUTE_KEY or TS_COMPUTE_KEY_FILE.");
            }

            return;
        }

        if (!enabledExplicitTrue && !hasUrl && !hasKey)
        {
            return;
        }

        var url = rawUrl?.Trim();
        var key = ServerConfig.ReadSecret(["TS_COMPUTE_KEY"], ["TS_COMPUTE_KEY_FILE"], allowEmpty: false);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || address.UserInfo.Length != 0 || address.AbsolutePath != "/" || address.Fragment.Length != 0 || address.Query.Length != 0
            || (address.Scheme != Uri.UriSchemeHttps && !(_localDev && address.IsLoopback && address.Scheme == Uri.UriSchemeHttp))
            || key is not { Length: >= 32 and <= 512 } || key.Any(static ch => ch is < '!' or > '~'))
        {
            throw new InvalidOperationException("Configure TS_COMPUTE_URL as a private HTTPS origin and set TS_COMPUTE_KEY or TS_COMPUTE_KEY_FILE.");
        }

        _client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(5),
        })
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    public void Dispose() => _client?.Dispose();

    internal static string? ValidateRollback(RollbackStackRequest? rollback)
    {
        if (rollback is null)
        {
            return "Check the rollback request body.";
        }

        if (rollback.Version is not null && !StackRules.ValidVersion(rollback.Version))
        {
            return "Check the target release version.";
        }

        if (rollback.ExpectedVersion is not null && !StackRules.ValidVersion(rollback.ExpectedVersion))
        {
            return "Check the expected stack version.";
        }

        return null;
    }

    internal async ValueTask<StackDeletionCheck> CheckOwnerAsync(SystemStore store, string userId, CancellationToken ct)
    {
        if (_client is null)
        {
            return true;
        }

        return await store.ListOwnedProjectIdsAsync(userId, ct) switch
        {
            string[] ids => await CheckProjectsAsync(ids, ct, forAccountDeletion: true),
            SystemStorageError => new HostingError(503, "storage_error", "Could not check the account's projects."),
        };
    }

    internal async ValueTask<StackDeletionCheck> CheckProjectsAsync(
        IReadOnlyList<string> ids,
        CancellationToken ct,
        bool forAccountDeletion = false)
    {
        if (_client is null || ids.Count == 0)
        {
            return true;
        }

        using var deadline = new CancellationTokenSource(CheckProjectsDeadline, _timeProvider);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        if (ids.Count == 1)
        {
            try
            {
                return await CheckSingleProjectAsync(ids[0], forAccountDeletion, abort.Token, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                LogUpstreamFailure(_logger, HttpMethod.Get.Method, ids[0], "reservation_check", "deadline_exceeded");
                return Unavailable();
            }
        }

        HostingError? blocking = null;
        try
        {
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = CheckProjectsConcurrency,
                CancellationToken = abort.Token,
            };
            await Parallel.ForEachAsync(ids, options, async (id, token) =>
            {
                var check = await CheckSingleProjectAsync(id, forAccountDeletion, token, ct);
                if (check is HostingError error && Interlocked.CompareExchange(ref blocking, error, null) is null)
                {
                    await abort.CancelAsync();
                }
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (blocking is { } error)
            {
                return error;
            }

            LogUpstreamFailure(_logger, HttpMethod.Get.Method, ids[0], "reservation_check", "deadline_exceeded");
            return Unavailable();
        }

        return blocking is { } found ? found : true;
    }

    internal async ValueTask<StackResult> SendAsync(
        string projectId, string? name, HttpMethod method, object? body, CancellationToken ct)
    {
        if (_client is null)
        {
            return new HostingError(503, "compute_unavailable", "Dedicated compute is unavailable on this server.");
        }

        if (name is not null && !StackRules.ValidName(name))
        {
            return Invalid("Check the stack name.");
        }

        var maxBodyBytes = MaxDeployBodyBytes;
        if (body is DeployStackRequest deploy)
        {
            if (StackRules.Check(deploy.Spec, !_localDev) is { } problem)
            {
                return Invalid(problem);
            }

            if (!string.Equals(deploy.Spec.Name, name, StringComparison.Ordinal))
            {
                return Invalid("The manifest name must match the requested stack.");
            }

            if (deploy.CreateOnly && deploy.ExpectedVersion is not null)
            {
                return Invalid("Check the stack name and deployment preconditions.");
            }

            if (deploy.ExpectedVersion is not null && !StackRules.ValidVersion(deploy.ExpectedVersion))
            {
                return Invalid("Check the expected stack version.");
            }
        }
        else if (body is RollbackStackRequest rollback)
        {
            if (ValidateRollback(rollback) is { } problem)
            {
                return Invalid(problem);
            }

            maxBodyBytes = MaxRollbackBodyBytes;
        }

        var path = $"/internal/compute/{Uri.EscapeDataString(projectId)}/stacks";
        if (name is not null)
        {
            path += "/" + name;
        }

        var fullPath = path + (body is DeployStackRequest ? "/deploy" : body is RollbackStackRequest ? "/rollback" : string.Empty);
        byte[]? bodyBytes = null;
        if (body is not null)
        {
            bodyBytes = JsonSerializer.SerializeToUtf8Bytes(body, HostingJson.Options);
            if (bodyBytes.Length > maxBodyBytes)
            {
                return Invalid(body is RollbackStackRequest
                    ? "Rollback requests are limited to 1 KiB."
                    : "Stack requests are limited to 256 KiB.");
            }
        }

        var stackLabel = name ?? "-";
        try
        {
            using var response = await SendHttpAsync(method, fullPath, bodyBytes, projectId, stackLabel, ct);
            var payload = await response.Content.ReadAsByteArrayAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                if (TryReadProblem(payload, status) is { } problem)
                {
                    return problem;
                }

                LogUpstreamStatus(_logger, method.Method, projectId, stackLabel, status, "unexpected_status");
                return Unavailable();
            }

            return ParseSuccessResponse(projectId, name, method, stackLabel, payload);
        }
        catch (JsonException)
        {
            LogResponseRejected(_logger, method.Method, projectId, stackLabel, "invalid_json");
            return Unavailable();
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            LogUpstreamFailure(_logger, method.Method, projectId, stackLabel, "transport_error");
            return Unavailable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LogUpstreamFailure(_logger, method.Method, projectId, stackLabel, "timeout");
            return Unavailable();
        }
    }

    private async ValueTask<StackDeletionCheck> CheckSingleProjectAsync(
        string projectId,
        bool forAccountDeletion,
        CancellationToken requestToken,
        CancellationToken callerToken)
    {
        try
        {
            var path = $"/internal/compute/{Uri.EscapeDataString(projectId)}/stacks/reservation/check";
            using var response = await SendGetWithRetryAsync(path, projectId, "reservation_check", requestToken);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                return new HostingError(
                    409,
                    "compute_reserved",
                    forAccountDeletion
                        ? $"Remove stacks and release dedicated compute capacity for project '{projectId}' before deleting the account."
                        : "Remove stacks and release dedicated compute capacity before deleting the project.");
            }

            if (response.StatusCode != HttpStatusCode.NoContent)
            {
                LogUpstreamStatus(_logger, HttpMethod.Get.Method, projectId, "reservation_check", (int)response.StatusCode, "unexpected_status");
                return Unavailable();
            }

            return true;
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            LogUpstreamFailure(_logger, HttpMethod.Get.Method, projectId, "reservation_check", "transport_error");
            return Unavailable();
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            if (requestToken.IsCancellationRequested)
            {
                throw;
            }

            LogUpstreamFailure(_logger, HttpMethod.Get.Method, projectId, "reservation_check", "timeout");
            return Unavailable();
        }
    }

    private async ValueTask<HttpResponseMessage> SendHttpAsync(
        HttpMethod method,
        string path,
        byte[]? bodyBytes,
        string projectId,
        string stackLabel,
        CancellationToken ct)
    {
        if (method == HttpMethod.Get && bodyBytes is null)
        {
            return await SendGetWithRetryAsync(path, projectId, stackLabel, ct);
        }

        using var request = new HttpRequestMessage(method, path);
        if (bodyBytes is not null)
        {
            request.Content = new ByteArrayContent(bodyBytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return await _client!.SendAsync(request, ct);
    }

    private async ValueTask<HttpResponseMessage> SendGetWithRetryAsync(
        string path,
        string projectId,
        string stackLabel,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var response = await _client!.GetAsync(path, ct);
                if (attempt == 0 && IsRetryableStatus(response.StatusCode))
                {
                    var failureClass = RetryStatusClass(response.StatusCode);
                    response.Dispose();
                    LogGetRetry(_logger, projectId, stackLabel, failureClass);
                    await Task.Delay(GetRetryDelay, _timeProvider, ct);
                    continue;
                }

                return response;
            }
            catch (Exception error) when (attempt == 0 && error is HttpRequestException or IOException)
            {
                LogGetRetry(_logger, projectId, stackLabel, "transport_error");
                await Task.Delay(GetRetryDelay, _timeProvider, ct);
            }
        }
    }

    private StackResult ParseSuccessResponse(string projectId, string? name, HttpMethod method, string stackLabel, byte[] payload)
    {
        if (name is null)
        {
            var list = JsonSerializer.Deserialize<StackList>(payload, HostingJson.Options);
            if (list?.Items is not { } items)
            {
                LogResponseRejected(_logger, method.Method, projectId, stackLabel, "malformed_response");
                return Unavailable();
            }

            if (items.Any(item => item is null || !string.Equals(item.ProjectId, projectId, StringComparison.Ordinal)))
            {
                LogResponseRejected(_logger, method.Method, projectId, stackLabel, "tenant_mismatch");
                return Unavailable();
            }

            return list;
        }

        if (method == HttpMethod.Delete)
        {
            var deleted = JsonSerializer.Deserialize<DeletedResponse>(payload, HostingJson.Options);
            if (deleted is null)
            {
                LogResponseRejected(_logger, method.Method, projectId, stackLabel, "malformed_response");
                return Unavailable();
            }

            if (!string.Equals(deleted.Id, name, StringComparison.Ordinal))
            {
                LogResponseRejected(_logger, method.Method, projectId, stackLabel, "stack_mismatch");
                return Unavailable();
            }

            return new DeletedResponse(name);
        }

        var info = JsonSerializer.Deserialize<StackInfo>(payload, HostingJson.Options);
        if (info is null)
        {
            LogResponseRejected(_logger, method.Method, projectId, stackLabel, "malformed_response");
            return Unavailable();
        }

        if (!string.Equals(info.ProjectId, projectId, StringComparison.Ordinal))
        {
            LogResponseRejected(_logger, method.Method, projectId, stackLabel, "tenant_mismatch");
            return Unavailable();
        }

        if (!string.Equals(info.Name, name, StringComparison.Ordinal))
        {
            LogResponseRejected(_logger, method.Method, projectId, stackLabel, "stack_mismatch");
            return Unavailable();
        }

        return info;
    }

    private static HostingError? TryReadProblem(byte[] payload, int status)
    {
        if (status is not (400 or 404 or 409))
        {
            return null;
        }

        Problem? error;
        try
        {
            error = JsonSerializer.Deserialize<Problem>(payload, HostingJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }

        if (error is not { Message: { } message } || !ValidProblemMessage(message))
        {
            return null;
        }

        return (status, error.Code) switch
        {
            (400, "invalid_stack") => new HostingError(400, "invalid_stack", message),
            (404, "stack_not_found") => new HostingError(404, "stack_not_found", message),
            (409, ("stack_conflict" or "stack_stopping" or "stack_capacity") and var code) => new HostingError(409, code, message),
            _ => null,
        };
    }

    private static bool ValidProblemMessage(string message) =>
        message.Length is > 0 and <= MaxProblemMessageLength
        && !string.IsNullOrWhiteSpace(message)
        && !message.Any(char.IsControl);

    private static bool IsRetryableStatus(HttpStatusCode status) =>
        status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static string RetryStatusClass(HttpStatusCode status) => status switch
    {
        HttpStatusCode.BadGateway => "status_502",
        HttpStatusCode.ServiceUnavailable => "status_503",
        _ => "status_504",
    };

    private static HostingError Invalid(string message) => new(400, "invalid_stack", message);

    private static HostingError Unavailable() =>
        new(503, "compute_unavailable", "The compute control plane could not confirm the request. Check status before retrying.");

    [LoggerMessage(EventId = 8300, Level = LogLevel.Warning, Message = "Compute bridge {Method} failed for project {ProjectId} stack {StackName} with status {StatusCode}: {FailureClass}")]
    private static partial void LogUpstreamStatus(ILogger logger, string method, string projectId, string stackName, int statusCode, string failureClass);

    [LoggerMessage(EventId = 8301, Level = LogLevel.Warning, Message = "Compute bridge {Method} failed for project {ProjectId} stack {StackName}: {FailureClass}")]
    private static partial void LogUpstreamFailure(ILogger logger, string method, string projectId, string stackName, string failureClass);

    [LoggerMessage(EventId = 8302, Level = LogLevel.Error, Message = "Compute bridge {Method} rejected response for project {ProjectId} stack {StackName}: {FailureClass}")]
    private static partial void LogResponseRejected(ILogger logger, string method, string projectId, string stackName, string failureClass);

    [LoggerMessage(EventId = 8303, Level = LogLevel.Warning, Message = "Compute bridge retrying GET for project {ProjectId} stack {StackName} after {FailureClass}")]
    private static partial void LogGetRetry(ILogger logger, string projectId, string stackName, string failureClass);
}
