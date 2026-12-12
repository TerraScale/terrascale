using System.Net.Http.Headers;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Stacks;

public readonly union StackResult(StackInfo, StackList, DeletedResponse, HostingError);
internal readonly union StackDeletionCheck(bool, HostingError);

public sealed class StackBridge : IDisposable
{
    private sealed record Problem(string Code, string Message);
    private readonly HttpClient? _client;

    public StackBridge(ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var url = Environment.GetEnvironmentVariable("TS_COMPUTE_URL");
        var key = Environment.GetEnvironmentVariable("TS_COMPUTE_KEY");
        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || address.UserInfo.Length != 0 || address.AbsolutePath != "/" || address.Fragment.Length != 0 || address.Query.Length != 0
            || (address.Scheme != Uri.UriSchemeHttps && !(config.IsLocalDev && address.IsLoopback && address.Scheme == Uri.UriSchemeHttp))
            || key is not { Length: >= 32 and <= 512 } || key.Any(ch => ch is < '!' or > '~'))
        {
            throw new InvalidOperationException("Configure TS_COMPUTE_URL as a private HTTPS origin and set TS_COMPUTE_KEY.");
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

    internal async ValueTask<StackDeletionCheck> CheckOwnerAsync(SystemStore store, string userId, CancellationToken ct)
    {
        if (_client is null)
        {
            return true;
        }

        return await store.ListOwnedProjectIdsAsync(userId, ct) switch
        {
            string[] ids => await CheckProjectsAsync(ids, ct),
            SystemStorageError => new HostingError(503, "storage_error", "Could not check the account's projects."),
        };
    }

    internal async ValueTask<StackDeletionCheck> CheckProjectsAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (_client is null)
        {
            return true;
        }

        try
        {
            foreach (var id in ids)
            {
                var path = $"/internal/compute/{Uri.EscapeDataString(id)}/stacks/reservation/check";
                using var response = await _client.GetAsync(path, ct);
                if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                {
                    return new HostingError(409, "compute_reserved", "Remove stacks and release dedicated compute capacity before deleting the project.");
                }
                if (response.StatusCode != System.Net.HttpStatusCode.NoContent)
                {
                    return Unavailable();
                }
            }
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or IOException ||
            (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Unavailable();
        }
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

        if (body is DeployStackRequest deploy)
        {
            if (StackRules.Check(deploy.Spec, !_client.BaseAddress!.IsLoopback) is { } problem)
            {
                return Invalid(problem);
            }
            if (deploy.Spec.Name != name)
            {
                return Invalid("The manifest name must match the requested stack.");
            }
        }

        var path = $"/internal/compute/{Uri.EscapeDataString(projectId)}/stacks";
        if (name is not null)
        {
            path += "/" + name;
        }

        using var request = new HttpRequestMessage(method,
            path + (body is DeployStackRequest ? "/deploy" : body is RollbackStackRequest ? "/rollback" : ""));
        if (body is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body, HostingJson.Options);
            if (bytes.Length > 256 * 1024)
            {
                return Invalid("Stack requests are limited to 256 KiB.");
            }

            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        try
        {
            using var response = await _client.SendAsync(request, ct);
            var payload = await response.Content.ReadAsByteArrayAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode is 400 or 404 or 409 &&
                    JsonSerializer.Deserialize<Problem>(payload, HostingJson.Options) is { Code: "invalid_stack" or "stack_not_found" or "stack_conflict" or "stack_capacity" } error)
                {
                    return new HostingError((int)response.StatusCode, error.Code, error.Message);
                }

                return Unavailable();
            }

            if (name is null)
            {
                return JsonSerializer.Deserialize<StackList>(payload, HostingJson.Options) is { Items: { } items } list
                    && items.All(item => item?.ProjectId == projectId) ? list : Unavailable();
            }

            if (method == HttpMethod.Delete)
            {
                return JsonSerializer.Deserialize<DeletedResponse>(payload, HostingJson.Options)?.Id == name
                    ? new DeletedResponse(name) : Unavailable();
            }

            return JsonSerializer.Deserialize<StackInfo>(payload, HostingJson.Options) is { } info
                && info.ProjectId == projectId && info.Name == name ? info : Unavailable();
        }
        catch (Exception error) when (error is JsonException or HttpRequestException or IOException ||
            (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Unavailable();
        }
    }

    private static HostingError Invalid(string message) => new(400, "invalid_stack", message);
    private static HostingError Unavailable() =>
        new(503, "compute_unavailable", "The compute control plane could not confirm the request. Check status before retrying.");
}
