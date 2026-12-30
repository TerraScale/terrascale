using System.Text.Json;

namespace TerraScale.Hosting;

public enum AbiFormat : byte
{
    Json = 1,
    MessagePack = 2,
}

public sealed record AbiMessage(AbiFormat Format, JsonElement Meta, ReadOnlyMemory<byte> Body);
public sealed record AbiMalformed(string Reason);
public readonly union AbiReadResult(AbiMessage, AbiMalformed);

public sealed record HostRequest(string Op, JsonElement Meta, ReadOnlyMemory<byte> Body);
public sealed record HostAnswer(JsonElement Result, ReadOnlyMemory<byte> Body = default)
{
    internal ReadOnlyMemory<byte> ResultJson { get; private init; }

    public JsonElement Result
    {
        get => ResultJson.IsEmpty ? field : JsonElement.Parse(ResultJson.Span);
        init
        {
            field = value;
            ResultJson = default;
        }
    } = Result;

    public static HostAnswer FromJson(ReadOnlyMemory<byte> json) => new(default(JsonElement)) { ResultJson = json };
}

public sealed record HostFailure(string Code, string Message, bool Retryable = false)
{
    public static HostFailure Invalid(string message) => new("invalid_request", message);
    public static HostFailure Missing(string message) => new("not_found", message);
    public static HostFailure Conflict(string message) => new("conflict", message, true);
    public static HostFailure Precondition(string message) => new("precondition_failed", message);
    public static HostFailure Forbidden(string message) => new("forbidden", message);
    public static HostFailure Limit(string message) => new("limit_exceeded", message);
    public static HostFailure Quota(string message) => new("quota_exceeded", message);
    public static HostFailure Unavailable(string message) => new("unavailable", message, true);
    public static HostFailure WrongRegion(string message) => new("wrong_region", message);
    public static HostFailure Timeout() => new("timeout", "The call did not finish before the deadline.");
    public static HostFailure Blocked(string message) => new("blocked_address", message);
    public static HostFailure Upstream(string message) => new("upstream_failed", message, true);
    public static HostFailure Internal() => new("internal", "The host call failed.");
}

public readonly union HostCallResult(HostAnswer, HostFailure);

public interface IAppHostModule
{
    string Name { get; }

    ValueTask<HostCallResult> CallAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken);
}
