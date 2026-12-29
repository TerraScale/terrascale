using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Queues;

namespace TerraScale.Server.Features.Hosting.Background;

internal sealed record BackgroundAppSnapshot(
    AppKey Key,
    string Version,
    AppManifest Manifest,
    DateTimeOffset UpdatedAt);

internal sealed record BackgroundPeerNode(
    string Node,
    string Region,
    bool Reachable,
    bool SilentPastThreshold);

internal sealed record BackgroundQueueTarget(
    AppKey Key,
    string QueueName,
    string DatabaseBinding,
    string EngineKey,
    string Export,
    int MaxAttempts,
    int Concurrency);

internal sealed record BackgroundPendingJob(
    string Id,
    AppKey Key,
    DateTimeOffset DueAt,
    string State,
    DateTimeOffset? LeaseUntil);

internal sealed record BackgroundWebLoad(int ActiveRequests)
{
    private int _active = ActiveRequests;

    public int Current => Volatile.Read(ref _active);

    public void Enter() => Interlocked.Increment(ref _active);

    public void Exit() => Interlocked.Decrement(ref _active);
}

internal interface IBackgroundAppSource
{
    ValueTask<IReadOnlyList<BackgroundAppSnapshot>> ListAllAsync(CancellationToken cancellationToken);

    ValueTask<AppReleaseLookupResult> GetCurrentAsync(AppKey key, CancellationToken cancellationToken);

    IDisposable Subscribe(Action<AppReleaseChanged> listener);

    ValueTask<string?> ResolveQueueEngineKeyAsync(AppKey key, AppQueueBinding queue, CancellationToken cancellationToken);
}

internal interface IBackgroundCluster
{
    string SelfNode { get; }

    string SelfRegion { get; }

    IReadOnlyList<BackgroundPeerNode> GetPeers(TimeSpan silenceThreshold);

    ValueTask<IReadOnlyList<string>> GetAppRegionsAsync(BackgroundAppSnapshot app, CancellationToken cancellationToken);

    void InvalidateRegions(AppKey key);
}

internal interface IBackgroundQueueSource
{
    ValueTask<AppQueueReceiveOutcome> ReceiveAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        int maxMessages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    ValueTask<AppQueueAckOutcome> AckAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        AppQueueMessage message,
        CancellationToken cancellationToken);

    ValueTask<AppQueueRetryOutcome> RetryAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        AppQueueMessage message,
        TimeSpan? delay,
        string? error,
        CancellationToken cancellationToken);

    ValueTask<AppQueueDeadLetterOutcome> DeadLetterAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        AppQueueMessage message,
        string? reason,
        CancellationToken cancellationToken);

    ValueTask<AppQueueExtendOutcome> ExtendLeaseAsync(
        BackgroundAppSnapshot app,
        BackgroundQueueTarget target,
        AppQueueMessage message,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    ValueTask<AppTenant?> ResolveTenantAsync(AppKey key, string tenantId, CancellationToken cancellationToken);
}

internal interface IBackgroundTenancy
{
    ValueTask<IReadOnlyList<AppTenant>> ListActiveTenantsWithFeatureAsync(
        AppKey key,
        AppTenancyBinding tenancy,
        CancellationToken cancellationToken);

    ValueTask<AppTenant?> ResolveTenantAsync(
        AppKey key,
        string tenantId,
        CancellationToken cancellationToken);

    ValueTask<bool> IsAllowedAsync(
        AppKey key,
        AppTenancyBinding tenancy,
        AppTenant? tenant,
        CancellationToken cancellationToken);
}

internal interface IBackgroundReleaseResolver
{
    ValueTask<AppReleaseLookupResult> ResolveAsync(
        AppKey key,
        AppTenant? tenant,
        CancellationToken cancellationToken);
}

internal interface IBackgroundInvoker
{
    ValueTask<AppCallResult> InvokeCurrentAsync(
        AppKey key,
        AppTrigger trigger,
        AppCaller? user,
        AppTenant? tenant,
        AppCall call,
        CancellationToken cancellationToken,
        string? traceparent = null);

    void RecordMissingExport(AppKey key, AppTrigger trigger, string version, string exportName, string? tenantId);

    void RecordFailure(AppKey key, AppTrigger trigger, string version, string errorCode, int durationMs, string? tenantId);

    void RecordError(
        AppKey key,
        AppTrigger trigger,
        string version,
        string exportName,
        string errorCode,
        string message,
        string? stack = null,
        string? tenantId = null,
        string? traceId = null,
        IReadOnlyDictionary<string, string>? tags = null)
    {
    }
}

internal static class BackgroundResultChecks
{
    public const string MissingExportCode = "app_missing_export";

    public static bool TryExtractFailure(AppCallResult result, out string errorCode, out bool missingExport)
    {
        var (failed, code, missing) = result switch
        {
            HostingError error => (true, NormalizeCode(error.Code), string.Equals(error.Code, MissingExportCode, StringComparison.Ordinal)),
            AppCallOutput output when IsFailureMeta(output.Meta, out var metaCode) => (true, metaCode, false),
            AppCallOutput => (false, string.Empty, false),
        };
        errorCode = code;
        missingExport = missing;
        return failed;
    }

    public static bool TryExtractAppOutputError(
        AppCallOutput output,
        out string errorCode,
        out string message,
        out string? stack)
    {
        errorCode = string.Empty;
        message = string.Empty;
        stack = null;
        var meta = output.Meta;
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (meta.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
        {
            errorCode = ReadErrorCode(meta) ?? "app_failed";
            message = ReadErrorMessage(meta) ?? $"Background handler failed with {errorCode}.";
            stack = ReadErrorStack(meta);
            return true;
        }

        if (meta.TryGetProperty("status", out var statusEl)
            && statusEl.ValueKind == JsonValueKind.Number
            && statusEl.TryGetInt32(out var status)
            && status >= 500)
        {
            errorCode = ReadErrorCode(meta) ?? "app_failed";
            message = ReadErrorMessage(meta) ?? $"Background handler returned status {status}.";
            stack = ReadErrorStack(meta);
            return true;
        }

        return false;
    }

    public static string? ExtractTraceId(string? traceparent)
    {
        if (string.IsNullOrWhiteSpace(traceparent))
        {
            return null;
        }

        var trimmed = traceparent.Trim();
        var firstDash = trimmed.IndexOf('-');
        if (firstDash < 0 || firstDash + 33 > trimmed.Length)
        {
            return null;
        }

        var secondDash = trimmed.IndexOf('-', firstDash + 1);
        if (secondDash - firstDash - 1 != 32)
        {
            return null;
        }

        var candidate = trimmed.AsSpan(firstDash + 1, 32);
        var allZero = true;
        for (var i = 0; i < candidate.Length; i++)
        {
            var c = candidate[i];
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F')))
            {
                return null;
            }

            if (c != '0')
            {
                allZero = false;
            }
        }

        return allZero ? null : candidate.ToString().ToLowerInvariant();
    }

    private static string? ReadErrorMessage(JsonElement meta)
    {
        if (meta.TryGetProperty("error", out var errorEl))
        {
            if (errorEl.ValueKind == JsonValueKind.Object
                && errorEl.TryGetProperty("message", out var msgEl)
                && msgEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(msgEl.GetString()))
            {
                return msgEl.GetString();
            }

            if (errorEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(errorEl.GetString()))
            {
                return errorEl.GetString();
            }
        }

        if (meta.TryGetProperty("message", out var topMsg)
            && topMsg.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(topMsg.GetString()))
        {
            return topMsg.GetString();
        }

        return null;
    }

    private static string? ReadErrorStack(JsonElement meta)
    {
        if (meta.TryGetProperty("error", out var errorEl)
            && errorEl.ValueKind == JsonValueKind.Object
            && errorEl.TryGetProperty("stack", out var nested)
            && nested.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(nested.GetString()))
        {
            return nested.GetString();
        }

        if (meta.TryGetProperty("stack", out var top)
            && top.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(top.GetString()))
        {
            return top.GetString();
        }

        return null;
    }

    private static bool IsFailureMeta(JsonElement meta, out string code)
    {
        code = string.Empty;
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (meta.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
        {
            code = ReadErrorCode(meta) ?? "app_failed";
            return true;
        }

        if (meta.TryGetProperty("status", out var statusEl)
            && statusEl.ValueKind == JsonValueKind.Number
            && statusEl.TryGetInt32(out var status)
            && status >= 400)
        {
            code = status >= 500 ? "app_failed" : "app_rejected";
            return true;
        }

        return false;
    }

    private static string? ReadErrorCode(JsonElement meta)
    {
        if (meta.TryGetProperty("error", out var errorEl))
        {
            if (errorEl.ValueKind == JsonValueKind.Object
                && errorEl.TryGetProperty("code", out var codeEl)
                && codeEl.ValueKind == JsonValueKind.String)
            {
                return NormalizeCode(codeEl.GetString());
            }

            if (errorEl.ValueKind == JsonValueKind.String)
            {
                return NormalizeCode(errorEl.GetString());
            }
        }

        return null;
    }

    private static string NormalizeCode(string? code)
    {
        if (code is { Length: > 0 and <= 48 })
        {
            for (var i = 0; i < code.Length; i++)
            {
                var c = code[i];
                if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_')
                {
                    return "app_failed";
                }
            }

            return code;
        }

        return "app_failed";
    }
}
