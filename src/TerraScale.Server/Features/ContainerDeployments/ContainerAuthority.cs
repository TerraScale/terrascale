using System.Globalization;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.ContainerDeployments;

public sealed record ContainerAuthorityConfig(string? Node)
{
    public const string NodeVariable = "TS_CONTAINERS_AUTHORITY_NODE";

    public static ContainerAuthorityConfig FromEnvironment() =>
        new(Environment.GetEnvironmentVariable(NodeVariable)?.Trim() is { Length: > 0 } node ? node : null);
}

public sealed partial class ContainerAuthorityMiddleware(
    RequestDelegate next,
    ReplicationConfig replication,
    PeerDiscovery discovery,
    PeerAuth peerAuth,
    ReplicationCoordinator coordinator,
    RequestAuth auth,
    SystemStore systemStore,
    RegionProxyClient proxyClient,
    ILogger<ContainerAuthorityMiddleware> logger,
    ContainerAuthorityConfig? config = null)
{
    public const string UnavailableCode = "containers_authority_unavailable";
    public const string LoopCode = "containers_authority_loop";

    private const string RoutePrefix = "projects/{projectId}/containers";
    private const int RetryAfterSeconds = 5;

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (config?.Node is not { } authority
            || HttpMethods.IsOptions(context.Request.Method)
            || ContainerProjectId(context) is not { } projectId)
        {
            return next(context);
        }

        return string.Equals(authority, replication.NodeId, StringComparison.Ordinal)
            ? ServeAsAuthorityAsync(context, projectId)
            : ForwardToAuthorityAsync(context, authority, projectId);
    }

    public static string? ContainerProjectId(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (RegistryAuthentication.TryGetRouteParts(context) is { } parts)
        {
            return parts[3].ToUpperInvariant();
        }

        if (context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } raw })
        {
            var pattern = raw.AsSpan().TrimStart('/');
            if (!IsContainerPattern(pattern))
            {
                return null;
            }

            return context.Request.RouteValues.TryGetValue("projectId", out var value) && value?.ToString() is { Length: > 0 } routed
                ? routed
                : null;
        }

        return MatchPath(context.Request.Path);
    }

    private static bool IsContainerPattern(ReadOnlySpan<char> pattern) =>
        pattern.StartsWith(RoutePrefix, StringComparison.OrdinalIgnoreCase)
        && (pattern.Length == RoutePrefix.Length || pattern[RoutePrefix.Length] == '/');

    private static string? MatchPath(PathString path)
    {
        if (!path.StartsWithSegments("/projects", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = (path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3
            && string.Equals(segments[0], "projects", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "containers", StringComparison.OrdinalIgnoreCase)
            ? segments[1]
            : null;
    }

    private async Task ServeAsAuthorityAsync(HttpContext context, string projectId)
    {
        if (HasHopHeader(context.Request)
            && peerAuth.Verify(context) is PeerAuthorized
            && context.Request.Headers[PeerAuth.NodeHeaderName].ToString() is { Length: > 0 } fromNode
            && await AuthorizeAsync(context, projectId) is { StatusCode: StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound }
            && await coordinator.PullSystemFromPeerAsync(fromNode, context.RequestAborted))
        {
            RequestAuth.InvalidateCallerCache(context);
        }

        await next(context);
    }

    private async Task ForwardToAuthorityAsync(HttpContext context, string authority, string projectId)
    {
        var cancellationToken = context.RequestAborted;
        if (await AuthorizeAsync(context, projectId) is { } denied)
        {
            ReadCacheHeaders.ApplyNoStore(context.Response);
            await RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message).ExecuteAsync(context);
            return;
        }

        if (HasHopHeader(context.Request))
        {
            LogLoop(logger, replication.NodeId, authority, ContainerAuthorityConfig.NodeVariable);
            await WriteUnavailableAsync(context, LoopCode, "Container deployments could not be routed to the release ledger node.");
            return;
        }

        if (discovery.Find(authority) is not { } peer)
        {
            LogUnknown(logger, authority, ContainerAuthorityConfig.NodeVariable);
            await WriteUnavailableAsync(context, UnavailableCode, "The container release ledger is unavailable. Retry in a few seconds.");
            return;
        }

        using var readBudget = proxyClient.StartReadBudget(context.Request);
        var failure = await proxyClient.ForwardAsync(context, peer, null, readBudget?.Token ?? CancellationToken.None, cancellationToken) switch
        {
            RegionProxied => null,
            RegionProxyTransportFailed failed => failed.Reason,
            RegionProxyTimedOut timedOut => $"no answer within {timedOut.Limit.TotalSeconds:0} s",
        };
        if (failure is not null && !context.Response.HasStarted)
        {
            LogUnreachable(logger, authority, failure);
            await WriteUnavailableAsync(context, UnavailableCode, "The container release ledger is unavailable. Retry in a few seconds.");
        }
    }

    private async ValueTask<AccessDenied?> AuthorizeAsync(HttpContext context, string projectId)
    {
        if (context.Features.Get<RegistryTokenGrant>() is { } grant
            && string.Equals(grant.ProjectId, projectId, StringComparison.Ordinal))
        {
            return null;
        }

        return await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, context, projectId, context.RequestAborted) switch
        {
            AccessDenied denied => denied,
            OwnerSessionGranted => null,
        };
    }

    private static Task WriteUnavailableAsync(HttpContext context, string code, string message)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, code, message).ExecuteAsync(context);
    }

    private static bool HasHopHeader(HttpRequest request) =>
        request.Headers.TryGetValue(DatabaseRegions.RegionHopHeader, out var values)
        && values.Count > 0
        && !string.IsNullOrWhiteSpace(values.ToString());

    [LoggerMessage(EventId = 8171, Level = LogLevel.Warning, Message = "Refused a forwarded container request on {LocalNode}; the container authority is {AuthorityNode}. Align {Variable} on every peer")]
    private static partial void LogLoop(ILogger logger, string localNode, string authorityNode, string variable);

    [LoggerMessage(EventId = 8172, Level = LogLevel.Warning, Message = "Container requests are refused because the container authority {Node} is not in the peer list; check {Variable} and the peer list")]
    private static partial void LogUnknown(ILogger logger, string node, string variable);

    [LoggerMessage(EventId = 8173, Level = LogLevel.Warning, Message = "Container request could not reach authority {Node}: {Reason}")]
    private static partial void LogUnreachable(ILogger logger, string node, string reason);
}
