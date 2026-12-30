namespace TerraScale;

public sealed record ApiErrorOperation(int Index, string? Collection = null, string? Id = null);

public readonly record struct ValidationFailed(string Code, string Message, string? RequestId = null, int StatusCode = 400)
{
    public ApiErrorOperation? Operation { get; init; }

    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct Unauthorized(string Code, string Message, string? RequestId = null)
{
    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct PlanLimitExceeded(string Code, string Message, string? RequestId = null)
{
    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct Forbidden(string Code, string Message, string? RequestId = null)
{
    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct NotFound(string Code, string Message, string? RequestId = null)
{
    public ApiErrorOperation? Operation { get; init; }

    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct Conflict(string Code, string Message, string? RequestId = null, int StatusCode = 409)
{
    public ApiErrorOperation? Operation { get; init; }

    public IReadOnlyList<string>? Databases { get; init; }

    public int? RetryAfterSeconds { get; init; }

    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct PayloadTooLarge(string Code, string Message, string? RequestId = null)
{
    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct RateLimited(string Code, string Message, int? RetryAfterSeconds, string? RequestId = null)
{
    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct ServiceUnavailable(string Code, string Message, int? RetryAfterSeconds, string? RequestId = null, bool OutcomeUnknown = false)
{
    public ApiErrorOperation? Operation { get; init; }

    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct ServerFailure(int StatusCode, string Code, string Message, string? RequestId = null, bool OutcomeUnknown = false)
{
    public int? RetryAfterSeconds { get; init; }

    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct UnexpectedResponse(int StatusCode, string Code, string Message, string? RequestId = null)
{
    public string? Region { get; init; }

    public IReadOnlyList<string>? Failover { get; init; }
}

public readonly record struct TransportFailure(string Message, bool OutcomeUnknown = false)
{
    public string Code { get; init; } = ApiErrorCodes.TransportFailure;
}

public readonly record struct RequestTimedOut(string Message, bool OutcomeUnknown = false);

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

public interface ISdkOutcome<TSelf>
    where TSelf : ISdkOutcome<TSelf>
{
    static abstract TSelf FromFailure(ApiFailure failure);
}

public static class ApiErrorCodes
{
    public const string ValidationError = "validation_error";
    public const string Unauthorized = "unauthorized";
    public const string KeyRevoked = "key_revoked";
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
    public const string TenantNotFound = "tenant_not_found";
    public const string TenantHasDatabases = "tenant_has_databases";
    public const string TenantAccessLimited = "tenant_access_limited";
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
    public const string HostingDisabled = "hosting_disabled";
    public const string EmailUnavailable = "email_unavailable";
    public const string WebhooksUnavailable = "webhooks_unavailable";
    public const string FeatureUnavailable = "feature_unavailable";
    public const string FunctionsBusy = "functions_busy";
    public const string FunctionsProjectBusy = "functions_project_busy";
    public const string FunctionsUnavailable = "functions_unavailable";
    public const string FunctionOutcomeUnknown = "function_outcome_unknown";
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
    public const string NotFound = "not_found";
    public const string OwnerSessionRequired = "owner_session_required";
    public const string CsrfBlocked = "csrf_blocked";
    public const string InternalError = "internal_error";
    public const string DatabaseBusy = "database_busy";
    public const string QueryTimeout = "query_timeout";

    public const string TransactionTimeout = "transaction_timeout";
    public const string StrongOwnerUnavailable = "strong_owner_unavailable";
    public const string QueueMoving = "queue_moving";
    public const string StrongOutcomeUnknown = "strong_outcome_unknown";
    public const string StrongConsistencyUnavailable = "strong_consistency_unavailable";
    public const string InsufficientScope = "insufficient_scope";
    public const string InsufficientRole = "insufficient_role";
    public const string InviteNotFound = "invite_not_found";
    public const string InviteEmailMismatch = "invite_email_mismatch";
    public const string MemberNotFound = "member_not_found";
    public const string OwnerImmutable = "owner_immutable";
    public const string PreconditionFailed = "precondition_failed";
    public const string PersonalDatabasesDisabled = "personal_databases_disabled";
    public const string PersonalDatabaseBlocked = "personal_database_blocked";
    public const string PersonalDatabasePending = "personal_database_pending";
    public const string AuthBusy = "auth_busy";
    public const string EmailUnverified = "email_unverified";
    public const string SubscriptionExists = "subscription_exists";
    public const string SubscriptionActive = "subscription_active";
    public const string BillingCustomerShared = "billing_customer_shared";
    public const string BillingProviderError = "billing_provider_error";
    public const string StripeError = "stripe_error";
    public const string QuotaUnavailable = "quota_unavailable";
    public const string FeatureDisabled = "feature_disabled";
    public const string ApiKeyRequired = "api_key_required";
    public const string LastAuthMethod = "last_auth_method";
    public const string SocialIdentityNotFound = "social_identity_not_found";
    public const string ColdStorageUnavailable = "cold_storage_unavailable";
    public const string PayloadTooLarge = "payload_too_large";
    public const string SessionNotFound = "session_not_found";
    public const string UserNotFound = "user_not_found";
    public const string PublicClient = "public_client";
    public const string InvalidReturnUrl = "invalid_return_url";
    public const string PasswordRequired = "password_required";
    public const string InvalidPassword = "invalid_password";
    public const string MfaCodeRequired = "mfa_code_required";
    public const string ReauthenticationRequired = "reauthentication_required";
    public const string InvalidMfaCode = "invalid_mfa_code";
    public const string InvalidMfaChallenge = "invalid_mfa_challenge";
    public const string MfaNotPending = "mfa_not_pending";
    public const string ProviderNotSupported = "provider_not_supported";
    public const string ProviderNotConfigured = "provider_not_configured";
    public const string InvalidEvents = "invalid_events";
    public const string InvalidDocumentId = "invalid_document_id";
    public const string InvalidLimit = "invalid_limit";
    public const string IndexNotFound = "index_not_found";
    public const string DeliveryInProgress = "delivery_in_progress";
    public const string WebhookPingRateLimited = "webhook_ping_rate_limited";
    public const string ObjectStorageError = "object_storage_error";
    public const string ObjectStorageUnavailable = "object_storage_unavailable";
    public const string SnapshotCorrupt = "snapshot_corrupt";
    public const string SnapshotStale = "snapshot_stale";
    public const string DatabaseDeleted = "database_deleted";
    public const string CredentialsRevoked = "credentials_revoked";
    public const string ServerShuttingDown = "server_shutting_down";
    public const string ApiKeyRevoked = "api_key_revoked";
    public const string ProjectDeleted = "project_deleted";
    public const string UnsupportedMediaType = "unsupported_media_type";
    public const string ServiceUnavailable = "service_unavailable";
    public const string InvalidRequest = "invalid_request";
    public const string InvalidClient = "invalid_client";
    public const string InvalidGrant = "invalid_grant";
    public const string InvalidScope = "invalid_scope";
    public const string InvalidToken = "invalid_token";
    public const string UnsupportedGrantType = "unsupported_grant_type";
    public const string UnsupportedTokenType = "unsupported_token_type";
    public const string TemporarilyUnavailable = "temporarily_unavailable";
    public const string TransportFailure = "transport_failure";
    public const string Redirected = "redirected";
    public const string EventTooLarge = "event_too_large";
    public const string CallbackPanicked = "callback_panicked";
    public const string TokenUnavailable = "token_unavailable";
    public const string UnknownRegion = "unknown_region";
    public const string RegionUnavailable = "region_unavailable";
    public const string UpstreamUnavailable = "upstream_unavailable";
    public const string UpstreamTimeout = "upstream_timeout";
    public const string SignatureMissing = "signature_missing";
    public const string SignatureMalformed = "signature_malformed";
    public const string SignatureExpired = "signature_expired";
    public const string SignatureMismatch = "signature_mismatch";
    public const string InvalidQuery = "invalid_query";
    public const string InvalidSpec = "invalid_spec";
    public const string LimitExceeded = "limit_exceeded";
    public const string StorageFailure = "storage_failure";
    public const string UnsupportedRuntime = "unsupported_runtime";
    public const string SettleTimeout = "settle_timeout";
    public const string DigestMismatch = "digest_mismatch";
    public const string InvalidBookmark = "invalid_bookmark";
    public const string ProjectMismatch = "project_mismatch";
    public const string LeaseLost = "lease_lost";
    public const string InvalidName = "invalid_name";
}

public static class ApiFailureExtensions
{
    extension(ApiFailure failure)
    {
        public int? StatusCode => failure switch
        {
            ValidationFailed v => v.StatusCode,
            Unauthorized => 401,
            PlanLimitExceeded => 402,
            Forbidden => 403,
            NotFound => 404,
            Conflict c => c.StatusCode,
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
            TransportFailure t => t.Code ?? ApiErrorCodes.TransportFailure,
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

        public string? Region => failure switch
        {
            ValidationFailed v => v.Region,
            Unauthorized u => u.Region,
            PlanLimitExceeded p => p.Region,
            Forbidden f => f.Region,
            NotFound n => n.Region,
            Conflict c => c.Region,
            PayloadTooLarge p => p.Region,
            RateLimited r => r.Region,
            ServiceUnavailable s => s.Region,
            ServerFailure s => s.Region,
            UnexpectedResponse u => u.Region,
            TransportFailure => null,
            RequestTimedOut => null,
        };

        public IReadOnlyList<string>? Failover => failure switch
        {
            ValidationFailed v => v.Failover,
            Unauthorized u => u.Failover,
            PlanLimitExceeded p => p.Failover,
            Forbidden f => f.Failover,
            NotFound n => n.Failover,
            Conflict c => c.Failover,
            PayloadTooLarge p => p.Failover,
            RateLimited r => r.Failover,
            ServiceUnavailable s => s.Failover,
            ServerFailure s => s.Failover,
            UnexpectedResponse u => u.Failover,
            TransportFailure => null,
            RequestTimedOut => null,
        };

        public ApiErrorOperation? Operation => failure switch
        {
            ValidationFailed v => v.Operation,
            NotFound n => n.Operation,
            Conflict c => c.Operation,
            ServiceUnavailable s => s.Operation,
            Unauthorized => null,
            PlanLimitExceeded => null,
            Forbidden => null,
            PayloadTooLarge => null,
            RateLimited => null,
            ServerFailure => null,
            UnexpectedResponse => null,
            TransportFailure => null,
            RequestTimedOut => null,
        };

        public int? RetryAfterSeconds => failure switch
        {
            RateLimited r => r.RetryAfterSeconds,
            ServiceUnavailable s => s.RetryAfterSeconds,
            ServerFailure s => s.RetryAfterSeconds,
            ValidationFailed => null,
            Unauthorized => null,
            PlanLimitExceeded => null,
            Forbidden => null,
            NotFound => null,
            Conflict c => c.RetryAfterSeconds,
            PayloadTooLarge => null,
            UnexpectedResponse => null,
            TransportFailure => null,
            RequestTimedOut => null,
        };

        public bool IsRetryable => failure switch
        {
            RateLimited r => !NeverRetryable(r.Code),
            ServiceUnavailable s => !s.OutcomeUnknown && !NeverRetryable(s.Code),
            ServerFailure s => !s.OutcomeUnknown && s.StatusCode is 502 or 504 && !NeverRetryable(s.Code),
            TransportFailure t => !t.OutcomeUnknown,
            RequestTimedOut t => !t.OutcomeUnknown,
            ValidationFailed => false,
            Unauthorized => false,
            PlanLimitExceeded => false,
            Forbidden => false,
            NotFound => false,
            Conflict => false,
            PayloadTooLarge => false,
            UnexpectedResponse => false,
        };

        public bool OutcomeUnknown => failure switch
        {
            ServiceUnavailable s => s.OutcomeUnknown,
            ServerFailure s => s.OutcomeUnknown,
            TransportFailure t => t.OutcomeUnknown,
            RequestTimedOut t => t.OutcomeUnknown,
            RateLimited => false,
            ValidationFailed => false,
            Unauthorized => false,
            PlanLimitExceeded => false,
            Forbidden => false,
            NotFound => false,
            Conflict => false,
            PayloadTooLarge => false,
            UnexpectedResponse => false,
        };

        internal bool EndsStream => failure switch
        {
            ValidationFailed => true,
            Unauthorized => true,
            Forbidden => true,
            NotFound => true,
            Conflict => true,
            PlanLimitExceeded => false,
            PayloadTooLarge => false,
            RateLimited => false,
            ServiceUnavailable => false,
            ServerFailure => false,
            UnexpectedResponse => false,
            TransportFailure => false,
            RequestTimedOut => false,
        };
    }

    internal static bool NotStarted(string code) => code is ApiErrorCodes.FunctionsBusy or ApiErrorCodes.FunctionsUnavailable || NothingStored(code);

    internal static bool NothingStored(string code) => code is ApiErrorCodes.QueueMoving or ApiErrorCodes.StrongOwnerUnavailable;

    internal static bool NeverRetryable(string code) => code is ApiErrorCodes.QueryTimeout
        or ApiErrorCodes.TransactionTimeout
        or ApiErrorCodes.FeatureUnavailable
        or ApiErrorCodes.BillingNotConfigured
        or ApiErrorCodes.ProviderNotConfigured
        or ApiErrorCodes.HostingDisabled
        or ApiErrorCodes.TieringDisabled
        or ApiErrorCodes.EmailUnavailable
        or ApiErrorCodes.WebhooksUnavailable;

    internal static ApiFailure FromStatus(
        int status,
        string code,
        string message,
        string? requestId,
        int? retryAfterSeconds,
        bool idempotent,
        string? region,
        IReadOnlyList<string>? failover,
        IReadOnlyList<string>? databases = null,
        ApiErrorOperation? operation = null) => status switch
    {
        400 or 422 => new ValidationFailed(code, message, requestId, status) { Operation = operation, Region = region, Failover = failover },
        401 => new Unauthorized(code, message, requestId) { Region = region, Failover = failover },
        402 => new PlanLimitExceeded(code, message, requestId) { Region = region, Failover = failover },
        403 => new Forbidden(code, message, requestId) { Region = region, Failover = failover },
        404 => new NotFound(code, message, requestId) { Operation = operation, Region = region, Failover = failover },
        409 or 412 => new Conflict(code, message, requestId, status) { Operation = operation, RetryAfterSeconds = retryAfterSeconds, Region = region, Failover = failover, Databases = databases },
        413 => new PayloadTooLarge(code, message, requestId) { Region = region, Failover = failover },
        429 => new RateLimited(code, message, retryAfterSeconds, requestId) { Region = region, Failover = failover },
        503 => new ServiceUnavailable(code, message, retryAfterSeconds, requestId, !idempotent && !NeverRetryable(code) && !NotStarted(code)) { Operation = operation, Region = region, Failover = failover },
        >= 500 => new ServerFailure(status, code, message, requestId, code == ApiErrorCodes.FunctionOutcomeUnknown || (!idempotent && status is 502 or 504 && !NeverRetryable(code))) { RetryAfterSeconds = retryAfterSeconds, Region = region, Failover = failover },
        < 500 => new UnexpectedResponse(status, code, message, requestId) { Region = region, Failover = failover },
    };

    internal static string FallbackCode(int status) => status switch
    {
        400 => ApiErrorCodes.ValidationError,
        401 => ApiErrorCodes.Unauthorized,
        402 => ApiErrorCodes.PlanLimitExceeded,
        403 => ApiErrorCodes.Forbidden,
        404 => ApiErrorCodes.NotFound,
        409 => ApiErrorCodes.Conflict,
        412 => ApiErrorCodes.PreconditionFailed,
        413 => ApiErrorCodes.PayloadTooLarge,
        429 => ApiErrorCodes.RateLimited,
        503 => ApiErrorCodes.ServiceUnavailable,
        >= 500 => ApiErrorCodes.ServerError,
        < 500 => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"http_{status}"),
    };
}
