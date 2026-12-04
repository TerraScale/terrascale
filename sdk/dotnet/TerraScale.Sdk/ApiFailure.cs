namespace TerraScale.Sdk;

public readonly record struct ValidationFailed(string Code, string Message, string? RequestId = null);

public readonly record struct Unauthorized(string Code, string Message, string? RequestId = null);

public readonly record struct PlanLimitExceeded(string Code, string Message, string? RequestId = null);

public readonly record struct Forbidden(string Code, string Message, string? RequestId = null);

public readonly record struct NotFound(string Code, string Message, string? RequestId = null);

public readonly record struct Conflict(string Code, string Message, string? RequestId = null);

public readonly record struct PayloadTooLarge(string Code, string Message, string? RequestId = null);

public readonly record struct RateLimited(string Code, string Message, int? RetryAfterSeconds, string? RequestId = null);

public readonly record struct ServiceUnavailable(string Code, string Message, int? RetryAfterSeconds, string? RequestId = null);

public readonly record struct ServerFailure(int StatusCode, string Code, string Message, string? RequestId = null);

public readonly record struct UnexpectedResponse(int StatusCode, string Code, string Message, string? RequestId = null);

public readonly record struct TransportFailure(string Message);

public readonly record struct RequestTimedOut(string Message);

public readonly union ApiFailure(
    ValidationFailed,
    Unauthorized,
    PlanLimitExceeded,
    Forbidden,
    NotFound,
    Conflict,
    PayloadTooLarge,
    RateLimited,
    ServiceUnavailable,
    ServerFailure,
    UnexpectedResponse,
    TransportFailure,
    RequestTimedOut);

internal interface ISdkOutcome<TSelf>
    where TSelf : ISdkOutcome<TSelf>
{
    static abstract TSelf FromFailure(ApiFailure failure);
}

public static class ApiErrorCodes
{
    public const string ValidationError = "validation_error";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string Conflict = "conflict";
    public const string InvalidCredentials = "invalid_credentials";
    public const string PlanLimitExceeded = "plan_limit_exceeded";
    public const string PlanNotFound = "plan_not_found";
    public const string PlanNotPurchasable = "plan_not_purchasable";
    public const string BillingNotConfigured = "billing_not_configured";
    public const string NoBillingCustomer = "no_billing_customer";
    public const string RateLimited = "rate_limited";
    public const string ProjectNotFound = "project_not_found";
    public const string KeyNotFound = "key_not_found";
    public const string OAuthClientNotFound = "oauth_client_not_found";
    public const string DatabaseNotFound = "database_not_found";
    public const string CollectionNotFound = "collection_not_found";
    public const string CollectionExists = "collection_exists";
    public const string DocumentNotFound = "document_not_found";
    public const string UniqueViolation = "unique_violation";
    public const string ForeignKeyViolation = "foreign_key_violation";
    public const string BucketNotFound = "bucket_not_found";
    public const string ObjectNotFound = "object_not_found";
    public const string ObjectTooLarge = "object_too_large";
    public const string InvalidKey = "invalid_key";
    public const string BackupNotFound = "backup_not_found";
    public const string BackupConflict = "backup_conflict";
    public const string BackupCorrupt = "backup_corrupt";
    public const string BackupTooLarge = "backup_too_large";
    public const string EvictionConflict = "eviction_conflict";
    public const string DatabaseEmpty = "database_empty";
    public const string TieringDisabled = "tiering_disabled";
    public const string FeatureUnavailable = "feature_unavailable";
    public const string StorageUnavailable = "storage_unavailable";
    public const string WebhookNotFound = "webhook_not_found";
    public const string WebhookLimitExceeded = "webhook_limit_exceeded";
    public const string InvalidRange = "invalid_range";
    public const string InvalidDatabase = "invalid_database";
    public const string InvalidCursor = "invalid_cursor";
    public const string RealtimeCapacityExceeded = "realtime_capacity_exceeded";
    public const string StorageError = "storage_error";
    public const string ServerError = "server_error";
    public const string InvalidJson = "invalid_json";
    public const string EmptyResponse = "empty_response";
    public const string InvalidDocument = "invalid_document";
    public const string InvalidEventStream = "invalid_event_stream";
}

public static class ApiFailureExtensions
{
    extension(ApiFailure failure)
    {
        public int? StatusCode => failure switch
        {
            ValidationFailed => 400,
            Unauthorized => 401,
            PlanLimitExceeded => 402,
            Forbidden => 403,
            NotFound => 404,
            Conflict => 409,
            PayloadTooLarge => 413,
            RateLimited => 429,
            ServiceUnavailable => 503,
            ServerFailure s => s.StatusCode,
            UnexpectedResponse u => u.StatusCode,
            TransportFailure => null,
            RequestTimedOut => null,
        };

        public string Code => failure switch
        {
            ValidationFailed v => v.Code,
            Unauthorized u => u.Code,
            PlanLimitExceeded p => p.Code,
            Forbidden f => f.Code,
            NotFound n => n.Code,
            Conflict c => c.Code,
            PayloadTooLarge p => p.Code,
            RateLimited r => r.Code,
            ServiceUnavailable s => s.Code,
            ServerFailure s => s.Code,
            UnexpectedResponse u => u.Code,
            TransportFailure => "transport_failure",
            RequestTimedOut => "timeout",
        };

        public string Message => failure switch
        {
            ValidationFailed v => v.Message,
            Unauthorized u => u.Message,
            PlanLimitExceeded p => p.Message,
            Forbidden f => f.Message,
            NotFound n => n.Message,
            Conflict c => c.Message,
            PayloadTooLarge p => p.Message,
            RateLimited r => r.Message,
            ServiceUnavailable s => s.Message,
            ServerFailure s => s.Message,
            UnexpectedResponse u => u.Message,
            TransportFailure t => t.Message,
            RequestTimedOut t => t.Message,
        };

        public string? RequestId => failure switch
        {
            ValidationFailed v => v.RequestId,
            Unauthorized u => u.RequestId,
            PlanLimitExceeded p => p.RequestId,
            Forbidden f => f.RequestId,
            NotFound n => n.RequestId,
            Conflict c => c.RequestId,
            PayloadTooLarge p => p.RequestId,
            RateLimited r => r.RequestId,
            ServiceUnavailable s => s.RequestId,
            ServerFailure s => s.RequestId,
            UnexpectedResponse u => u.RequestId,
            TransportFailure => null,
            RequestTimedOut => null,
        };

        public int? RetryAfterSeconds => failure switch
        {
            RateLimited r => r.RetryAfterSeconds,
            ServiceUnavailable s => s.RetryAfterSeconds,
            ValidationFailed => null,
            Unauthorized => null,
            PlanLimitExceeded => null,
            Forbidden => null,
            NotFound => null,
            Conflict => null,
            PayloadTooLarge => null,
            ServerFailure => null,
            UnexpectedResponse => null,
            TransportFailure => null,
            RequestTimedOut => null,
        };

        public bool IsRetryable => failure switch
        {
            RateLimited => true,
            ServiceUnavailable => true,
            ServerFailure => true,
            TransportFailure => true,
            RequestTimedOut => true,
            ValidationFailed => false,
            Unauthorized => false,
            PlanLimitExceeded => false,
            Forbidden => false,
            NotFound => false,
            Conflict => false,
            PayloadTooLarge => false,
            UnexpectedResponse => false,
        };
    }

    internal static ApiFailure FromStatus(int status, string code, string message, string? requestId, int? retryAfterSeconds) => status switch
    {
        400 => new ValidationFailed(code, message, requestId),
        401 => new Unauthorized(code, message, requestId),
        402 => new PlanLimitExceeded(code, message, requestId),
        403 => new Forbidden(code, message, requestId),
        404 => new NotFound(code, message, requestId),
        409 => new Conflict(code, message, requestId),
        413 => new PayloadTooLarge(code, message, requestId),
        422 => new ValidationFailed(code, message, requestId),
        429 => new RateLimited(code, message, retryAfterSeconds, requestId),
        503 => new ServiceUnavailable(code, message, retryAfterSeconds, requestId),
        >= 500 => new ServerFailure(status, code, message, requestId),
        < 500 => new UnexpectedResponse(status, code, message, requestId),
    };

    internal static string FallbackCode(int status) => status switch
    {
        400 => ApiErrorCodes.ValidationError,
        401 => ApiErrorCodes.Unauthorized,
        402 => ApiErrorCodes.PlanLimitExceeded,
        403 => ApiErrorCodes.Forbidden,
        404 => "not_found",
        409 => ApiErrorCodes.Conflict,
        413 => "payload_too_large",
        429 => ApiErrorCodes.RateLimited,
        503 => "service_unavailable",
        >= 500 => ApiErrorCodes.ServerError,
        < 500 => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"http_{status}"),
    };
}
