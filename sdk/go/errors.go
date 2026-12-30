package terrascale

import (
	"context"
	"errors"
	"net/http"
	"strconv"
	"strings"
	"time"
)

type ErrorKind string

const (
	KindHTTP    ErrorKind = "http"
	KindNetwork ErrorKind = "network"
	KindTimeout ErrorKind = "timeout"
	KindAborted ErrorKind = "aborted"
	KindParse   ErrorKind = "parse"
	KindInvalid ErrorKind = "invalid"
)

type ErrorCategory string

const (
	CategoryValidation         ErrorCategory = "validation"
	CategoryUnauthorized       ErrorCategory = "unauthorized"
	CategoryPlanLimitExceeded  ErrorCategory = "plan_limit_exceeded"
	CategoryForbidden          ErrorCategory = "forbidden"
	CategoryNotFound           ErrorCategory = "not_found"
	CategoryConflict           ErrorCategory = "conflict"
	CategoryPayloadTooLarge    ErrorCategory = "payload_too_large"
	CategoryRateLimited        ErrorCategory = "rate_limited"
	CategoryServiceUnavailable ErrorCategory = "service_unavailable"
	CategoryServer             ErrorCategory = "server"
	CategoryUnexpected         ErrorCategory = "unexpected"
	CategoryNetwork            ErrorCategory = "network"
	CategoryTimeout            ErrorCategory = "timeout"
	CategoryAborted            ErrorCategory = "aborted"
	CategoryParse              ErrorCategory = "parse"
	CategoryInvalid            ErrorCategory = "invalid"
)

const (
	CodeUnauthorized               = "unauthorized"
	CodeInvalidCredentials         = "invalid_credentials"
	CodeForbidden                  = "forbidden"
	CodeConflict                   = "conflict"
	CodeValidationError            = "validation_error"
	CodeProjectNotFound            = "project_not_found"
	CodeDatabaseNotFound           = "database_not_found"
	CodeCollectionNotFound         = "collection_not_found"
	CodeCollectionExists           = "collection_exists"
	CodeDocumentNotFound           = "document_not_found"
	CodeKeyNotFound                = "key_not_found"
	CodeBucketNotFound             = "bucket_not_found"
	CodeObjectNotFound             = "object_not_found"
	CodeInvalidKey                 = "invalid_key"
	CodeUniqueViolation            = "unique_violation"
	CodeForeignKeyViolation        = "foreign_key_violation"
	CodeStorageError               = "storage_error"
	CodePlanLimitExceeded          = "plan_limit_exceeded"
	CodePlanNotFound               = "plan_not_found"
	CodePlanNotPurchasable         = "plan_not_purchasable"
	CodeBillingNotConfigured       = "billing_not_configured"
	CodeNoBillingCustomer          = "no_billing_customer"
	CodeRateLimited                = "rate_limited"
	CodeOAuthClientNotFound        = "oauth_client_not_found"
	CodeObjectTooLarge             = "object_too_large"
	CodeBackupNotFound             = "backup_not_found"
	CodeBackupConflict             = "backup_conflict"
	CodeBackupCorrupt              = "backup_corrupt"
	CodeBackupTooLarge             = "backup_too_large"
	CodeEvictionConflict           = "eviction_conflict"
	CodeDatabaseEmpty              = "database_empty"
	CodeTieringDisabled            = "tiering_disabled"
	CodeFeatureUnavailable         = "feature_unavailable"
	CodeStorageUnavailable         = "storage_unavailable"
	CodeWebhookNotFound            = "webhook_not_found"
	CodeWebhookLimitExceeded       = "webhook_limit_exceeded"
	CodeInvalidRange               = "invalid_range"
	CodeInvalidDatabase            = "invalid_database"
	CodeInvalidCursor              = "invalid_cursor"
	CodeRealtimeCapacityExceeded   = "realtime_capacity_exceeded"
	CodeOwnerSessionRequired       = "owner_session_required"
	CodeCsrfBlocked                = "csrf_blocked"
	CodeInternalError              = "internal_error"
	CodeDatabaseBusy               = "database_busy"
	CodeQueryTimeout               = "query_timeout"
	CodeTransactionTimeout         = "transaction_timeout"
	CodeStrongOwnerUnavailable     = "strong_owner_unavailable"
	CodeQueueMoving                = "queue_moving"
	CodeStrongOutcomeUnknown       = "strong_outcome_unknown"
	CodeStrongNotOffered           = "strong_consistency_unavailable"
	CodeInsufficientScope          = "insufficient_scope"
	CodeInsufficientRole           = "insufficient_role"
	CodeInviteNotFound             = "invite_not_found"
	CodeInviteEmailMismatch        = "invite_email_mismatch"
	CodeMemberNotFound             = "member_not_found"
	CodeOwnerImmutable             = "owner_immutable"
	CodePreconditionFailed         = "precondition_failed"
	CodeAuthBusy                   = "auth_busy"
	CodeColdStorageUnavailable     = "cold_storage_unavailable"
	CodePayloadTooLarge            = "payload_too_large"
	CodeObjectStorageError         = "object_storage_error"
	CodeObjectStorageUnavailable   = "object_storage_unavailable"
	CodeSessionNotFound            = "session_not_found"
	CodeIndexNotFound              = "index_not_found"
	CodePublicClient               = "public_client"
	CodeInvalidEvents              = "invalid_events"
	CodeInvalidDocumentID          = "invalid_document_id"
	CodeInvalidLimit               = "invalid_limit"
	CodeInvalidReturnURL           = "invalid_return_url"
	CodeProviderNotSupported       = "provider_not_supported"
	CodeProviderNotConfigured      = "provider_not_configured"
	CodeSnapshotStale              = "snapshot_stale"
	CodeSnapshotCorrupt            = "snapshot_corrupt"
	CodeDatabaseDeleted            = "database_deleted"
	CodeWebhookPingRateLimited     = "webhook_ping_rate_limited"
	CodeServiceUnavailable         = "service_unavailable"
	CodeUnsupportedMediaType       = "unsupported_media_type"
	CodeInvalidGrant               = "invalid_grant"
	CodeInvalidClient              = "invalid_client"
	CodeInvalidScope               = "invalid_scope"
	CodeInvalidToken               = "invalid_token"
	CodeUnsupportedGrantType       = "unsupported_grant_type"
	CodeUnsupportedTokenType       = "unsupported_token_type"
	CodeTemporarilyUnavailable     = "temporarily_unavailable"
	CodeCredentialsRevoked         = "credentials_revoked"
	CodeAPIKeyRevoked              = "api_key_revoked"
	CodeProjectDeleted             = "project_deleted"
	CodeIdleTimeout                = "idle_timeout"
	CodeStreamEnded                = "stream_ended"
	CodeEventTooLarge              = "event_too_large"
	CodeInvalidEventStream         = "invalid_event_stream"
	CodeSignatureMissing           = "signature_missing"
	CodeSignatureMalformed         = "signature_malformed"
	CodeSignatureExpired           = "signature_expired"
	CodeSignatureMismatch          = "signature_mismatch"
	CodeMissingSecret              = "missing_secret"
	CodeCryptoUnavailable          = "crypto_unavailable"
	CodeNotFound                   = "not_found"
	CodeBadRequest                 = "bad_request"
	CodeServerError                = "server_error"
	CodeHTTPError                  = "http_error"
	CodeRedirected                 = "redirected"
	CodeNetworkError               = "network_error"
	CodeTimeout                    = "timeout"
	CodeAborted                    = "aborted"
	CodeParseError                 = "parse_error"
	CodeAggregateOptionIgnored     = "aggregate_option_ignored"
	CodeInvalidRequest             = "invalid_request"
	CodeInvalidDocument            = "invalid_document"
	CodeInvalidJSON                = "invalid_json"
	CodeEmptyResponse              = "empty_response"
	CodeDeliveryInProgress         = "delivery_in_progress"
	CodeUserNotFound               = "user_not_found"
	CodeServerShuttingDown         = "server_shutting_down"
	CodeDigestMismatch             = "digest_mismatch"
	CodeSettleTimeout              = "settle_timeout"
	CodeEmptyToken                 = "empty_token"
	CodeTokenUnavailable           = "token_unavailable"
	CodeCallbackPanicked           = "callback_panicked"
	CodeUnknownRegion              = "unknown_region"
	CodeRegionUnavailable          = "region_unavailable"
	CodeUpstreamUnavailable        = "upstream_unavailable"
	CodeUpstreamTimeout            = "upstream_timeout"
	CodeEmailUnverified            = "email_unverified"
	CodeSubscriptionExists         = "subscription_exists"
	CodeSubscriptionActive         = "subscription_active"
	CodeBillingCustomerShared      = "billing_customer_shared"
	CodeBillingProviderError       = "billing_provider_error"
	CodeStripeError                = "stripe_error"
	CodeQuotaUnavailable           = "quota_unavailable"
	CodeFeatureDisabled            = "feature_disabled"
	CodeApiKeyRequired             = "api_key_required"
	CodePasswordRequired           = "password_required"
	CodeInvalidPassword            = "invalid_password"
	CodeMfaCodeRequired            = "mfa_code_required"
	CodeReauthenticationRequired   = "reauthentication_required"
	CodeInvalidMfaCode             = "invalid_mfa_code"
	CodeInvalidMfaChallenge        = "invalid_mfa_challenge"
	CodeLastAuthMethod             = "last_auth_method"
	CodeMfaNotPending              = "mfa_not_pending"
	CodeSocialIdentityNotFound     = "social_identity_not_found"
	CodeInvalidBookmark            = "invalid_bookmark"
	CodeProjectMismatch            = "project_mismatch"
	CodePersonalDatabasesDisabled  = "personal_databases_disabled"
	CodePersonalDatabaseBlocked    = "personal_database_blocked"
	CodePersonalDatabasePending    = "personal_database_pending"
	CodeUnsupportedRuntime         = "unsupported_runtime"
	CodeInvalidSpec                = "invalid_spec"
	CodeInvalidQuery               = "invalid_query"
	CodeLimitExceeded              = "limit_exceeded"
	CodeStorageFailure             = "storage_failure"
	CodeVectorSearchBudgetExceeded = "vector_search_budget_exceeded"
	CodeKeyRevoked                 = "key_revoked"
	CodeTenantNotFound             = "tenant_not_found"
	CodeTenantHasDatabases         = "tenant_has_databases"
	CodeTenantAccessLimited        = "tenant_access_limited"
	CodeHostingDisabled            = "hosting_disabled"
	CodeEmailUnavailable           = "email_unavailable"
	CodeWebhooksUnavailable        = "webhooks_unavailable"
	CodeFunctionsBusy              = "functions_busy"
	CodeFunctionsProjectBusy       = "functions_project_busy"
	CodeFunctionsUnavailable       = "functions_unavailable"
	CodeFunctionOutcomeUnknown     = "function_outcome_unknown"
	CodeTransactionUnknown         = "transaction_unknown"
	CodeInvalidResponse            = "invalid_response"
	CodeIncompleteExport           = "incomplete_export"
	CodeQueueInvalidOptions        = "queue_invalid_options"
	CodeQueueInvalidRecord         = "queue_invalid_record"
	CodeJobsRegionNotSingle        = "jobs_region_not_single"
	CodeJobsInvalidOptions         = "jobs_invalid_options"
	CodeJobsInvalidRecord          = "jobs_invalid_record"
	CodeJobNotFound                = "job_not_found"
	CodeJobExists                  = "job_exists"
	CodeJobConflict                = "job_conflict"
)

type ErrorOperation struct {
	Index      int    `json:"index"`
	Collection string `json:"collection,omitempty"`
	ID         string `json:"id,omitempty"`
}

type SdkError struct {
	Kind                    ErrorKind
	Category                ErrorCategory
	Status                  int
	Code                    string
	Message                 string
	RequestID               string
	RetryAfterSeconds       int
	HasRetryAfter           bool
	OutcomeUnknown          bool
	Region                  string
	Failover                []string
	Operation               *ErrorOperation
	Databases               []string
	Elapsed                 time.Duration
	OriginHost              string
	ResponseHeadersReceived bool
	Body                    []byte
	Cause                   error
	unreached               bool
	socketReset             bool
	wire                    bool
	wireRetryable           bool
}

func (e *SdkError) Error() string {
	var b strings.Builder
	b.Grow(len(e.Code) + len(e.Message) + len(e.RequestID) + 48)
	b.WriteString("terrascale: ")
	b.WriteString(e.Code)
	if e.Message != "" {
		b.WriteString(": ")
		b.WriteString(e.Message)
	}
	if e.Status != 0 {
		b.WriteString(" (status ")
		b.WriteString(strconv.Itoa(e.Status))
		b.WriteByte(')')
	}
	if e.RequestID != "" {
		b.WriteString(" [request ")
		b.WriteString(e.RequestID)
		b.WriteByte(']')
	}
	return b.String()
}

func (e *SdkError) Unwrap() error {
	return e.Cause
}

func (e *SdkError) Retryable() bool {
	if e.OutcomeUnknown || neverRetryable(e.Code) {
		return false
	}
	if e.wire {
		return e.wireRetryable
	}
	switch e.Kind {
	case KindNetwork, KindTimeout:
		return true
	case KindHTTP:
		return retryableStatus(e.Status)
	}
	return false
}

func neverRetryable(code string) bool {
	switch code {
	case CodeFeatureUnavailable, CodeBillingNotConfigured, CodeProviderNotConfigured, CodeTieringDisabled, CodeQueryTimeout, CodeTransactionTimeout, CodeHostingDisabled, CodeEmailUnavailable, CodeWebhooksUnavailable:
		return true
	}
	return false
}

func retryableStatus(status int) bool {
	switch status {
	case http.StatusTooManyRequests, http.StatusBadGateway, http.StatusServiceUnavailable, http.StatusGatewayTimeout:
		return true
	}
	return false
}

func (e *SdkError) markOutcome(idempotent bool) *SdkError {
	return e.markOutcomeFor(idempotent, false)
}

func (e *SdkError) markOutcomeFor(idempotent, atomicWrite bool) *SdkError {
	if e.Code == CodeFunctionOutcomeUnknown {
		e.OutcomeUnknown = true
		e.wireRetryable = false
		return e
	}
	if e.Kind == KindHTTP && e.Status == http.StatusServiceUnavailable && (e.Code == CodeFunctionsBusy || e.Code == CodeFunctionsUnavailable || e.Code == CodeStrongOwnerUnavailable || e.Code == CodeQueueMoving) {
		e.OutcomeUnknown = false
		return e
	}
	if e.unreached || neverRetryable(e.Code) {
		return e
	}
	if atomicWrite {
		switch e.Kind {
		case KindNetwork, KindTimeout, KindParse, KindAborted:
			e.OutcomeUnknown = true
			e.wireRetryable = false
		case KindHTTP:
			if e.Status == http.StatusRequestTimeout || e.Status == http.StatusInternalServerError || e.Status == http.StatusBadGateway || e.Status == http.StatusServiceUnavailable || e.Status == http.StatusGatewayTimeout {
				e.OutcomeUnknown = true
				e.wireRetryable = false
			}
		}
		return e
	}
	if idempotent {
		return e
	}
	switch e.Kind {
	case KindNetwork, KindTimeout:
		e.OutcomeUnknown = true
	case KindHTTP:
		e.OutcomeUnknown = e.Status == http.StatusBadGateway || e.Status == http.StatusServiceUnavailable || e.Status == http.StatusGatewayTimeout
	}
	return e
}

func streamReconnectable(e *SdkError) bool {
	if e.wire {
		return e.wireRetryable
	}
	switch e.Kind {
	case KindNetwork, KindTimeout:
		return true
	case KindHTTP:
		return e.Status >= http.StatusInternalServerError || e.Status == http.StatusRequestTimeout || e.Status == http.StatusTooEarly || e.Status == http.StatusTooManyRequests
	}
	return false
}

func IsRetryable(err error) bool {
	var sdkErr *SdkError
	if errors.As(err, &sdkErr) {
		return sdkErr.Retryable()
	}
	return false
}

func AsSdkError(err error) (*SdkError, bool) {
	var sdkErr *SdkError
	if errors.As(err, &sdkErr) {
		return sdkErr, true
	}
	return nil, false
}

func ErrorCode(err error) string {
	if sdkErr, ok := AsSdkError(err); ok {
		return sdkErr.Code
	}
	return ""
}

func IsNotFound(err error) bool {
	sdkErr, ok := AsSdkError(err)
	return ok && sdkErr.Category == CategoryNotFound
}

func IsConflict(err error) bool {
	sdkErr, ok := AsSdkError(err)
	return ok && sdkErr.Category == CategoryConflict
}

func Categorize(kind ErrorKind, status int) ErrorCategory {
	switch kind {
	case KindNetwork:
		return CategoryNetwork
	case KindTimeout:
		return CategoryTimeout
	case KindAborted:
		return CategoryAborted
	case KindParse:
		return CategoryParse
	case KindInvalid:
		return CategoryInvalid
	}
	return CategorizeStatus(status)
}

func CategorizeStatus(status int) ErrorCategory {
	switch status {
	case 400, 416, 422:
		return CategoryValidation
	case 401:
		return CategoryUnauthorized
	case 402:
		return CategoryPlanLimitExceeded
	case 403:
		return CategoryForbidden
	case 404:
		return CategoryNotFound
	case 409, 412:
		return CategoryConflict
	case 413:
		return CategoryPayloadTooLarge
	case 429:
		return CategoryRateLimited
	case 503:
		return CategoryServiceUnavailable
	}
	if status >= 500 {
		return CategoryServer
	}
	return CategoryUnexpected
}

func NewSdkError(kind ErrorKind, code, message string, status int, cause error) *SdkError {
	return &SdkError{
		Kind:     kind,
		Category: Categorize(kind, status),
		Status:   status,
		Code:     code,
		Message:  message,
		Cause:    cause,
	}
}

func validationError(message string) *SdkError {
	return NewSdkError(KindInvalid, CodeValidationError, message, 0, nil)
}

func invalidDocumentError(message string) *SdkError {
	return NewSdkError(KindInvalid, CodeInvalidDocument, message, 0, nil)
}

func invalidRequestError(message string, cause error) *SdkError {
	return NewSdkError(KindInvalid, CodeInvalidRequest, message, 0, cause)
}

func parseError(message string, status int, cause error) *SdkError {
	return NewSdkError(KindParse, CodeParseError, message, status, cause)
}

func networkError(cause error) *SdkError {
	msg := "Network request failed"
	if cause != nil {
		msg += ": " + cause.Error()
	}
	return NewSdkError(KindNetwork, CodeNetworkError, msg, 0, cause)
}

type timeoutCause struct {
	text string
}

func (c *timeoutCause) Error() string { return c.text }

func (c *timeoutCause) Is(target error) bool { return target == context.DeadlineExceeded }

var (
	errRequestTimeout = &timeoutCause{text: "terrascale: request timeout"}
	errNoProgress     = &timeoutCause{text: "terrascale: request made no progress"}
)

func timeoutError(message string, cause error) *SdkError {
	return NewSdkError(KindTimeout, CodeTimeout, message, 0, cause)
}

func abortedError(cause error) *SdkError {
	return NewSdkError(KindAborted, CodeAborted, "Request was aborted.", 0, cause)
}

func contextError(ctx context.Context, cause error) *SdkError {
	if errors.Is(ctx.Err(), context.DeadlineExceeded) {
		return NewSdkError(KindTimeout, CodeTimeout, "Request deadline exceeded.", 0, cause)
	}
	return abortedError(cause)
}

func eventTooLargeError(limit int, option string) *SdkError {
	return NewSdkError(KindParse, CodeEventTooLarge, "An event stream line or event exceeded the "+strconv.Itoa(limit)+"-byte limit; raise "+option+" to accept larger events. Reconnecting with backoff.", 0, nil)
}

func checkMaxEventBytes(limit int, option string) *SdkError {
	if limit >= MinEventBytes {
		return nil
	}
	return validationError(option + " must be at least " + strconv.Itoa(MinEventBytes) + " bytes, the smallest event limit the server accepts; got " + strconv.Itoa(limit) + ". Leave it 0 for the default of " + strconv.Itoa(DefaultMaxEventBytes) + ".")
}
