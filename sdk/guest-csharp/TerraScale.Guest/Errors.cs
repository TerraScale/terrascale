using System.Text.Json;

namespace TerraScale.Guest;

public enum HostErrorCode
{
    InvalidRequest,
    NotFound,
    Conflict,
    PreconditionFailed,
    Forbidden,
    LimitExceeded,
    QuotaExceeded,
    Unavailable,
    WrongRegion,
    Timeout,
    BlockedAddress,
    UpstreamFailed,
    Internal,
}

public sealed record HostError(string Code, string Message, bool Retryable = false)
{
    public HostErrorCode Kind => Code switch
    {
        "invalid_request" => HostErrorCode.InvalidRequest,
        "not_found" => HostErrorCode.NotFound,
        "conflict" => HostErrorCode.Conflict,
        "precondition_failed" => HostErrorCode.PreconditionFailed,
        "forbidden" => HostErrorCode.Forbidden,
        "limit_exceeded" => HostErrorCode.LimitExceeded,
        "quota_exceeded" => HostErrorCode.QuotaExceeded,
        "unavailable" => HostErrorCode.Unavailable,
        "wrong_region" => HostErrorCode.WrongRegion,
        "timeout" => HostErrorCode.Timeout,
        "blocked_address" => HostErrorCode.BlockedAddress,
        "upstream_failed" => HostErrorCode.UpstreamFailed,
        _ => HostErrorCode.Internal,
    };

    public bool IsNotFound => Kind == HostErrorCode.NotFound;
    public bool IsConflict => Kind == HostErrorCode.Conflict;
    public bool IsPreconditionFailed => Kind == HostErrorCode.PreconditionFailed;
    public bool IsForbidden => Kind == HostErrorCode.Forbidden;
    public bool IsTimeout => Kind == HostErrorCode.Timeout;
    public bool IsLimitExceeded => Kind == HostErrorCode.LimitExceeded;

    public static HostError Internal(string message) => new("internal", message, false);
    public static HostError Invalid(string message) => new("invalid_request", message, false);
}

public sealed record HostUnit
{
    public static readonly HostUnit Value = new();
}

public sealed record NotFound
{
    public static readonly NotFound Value = new();
}

public sealed record DeletedFlag(bool Deleted);
public sealed record BytePayload(byte[] Bytes);

public readonly union UnitResult(HostUnit, HostError);
public readonly union DeleteResult(DeletedFlag, HostError);
public readonly union JsonResult(JsonElement, HostError);
public readonly union BytesResult(BytePayload, HostError);
public readonly union DecodedResult<T>(T, HostError);
