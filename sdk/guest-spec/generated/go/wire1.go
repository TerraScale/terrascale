package wire

import "encoding/json"

type FilesGetInput struct {
	Op string `json:"op"`
	Bucket string `json:"bucket"`
	Key string `json:"key"`
	Offset *int64 `json:"offset,omitempty"`
	Length *int64 `json:"length,omitempty"`
}

type FilesGetOutput struct {
	Key string `json:"key"`
	SizeBytes int64 `json:"sizeBytes"`
	Sha256 string `json:"sha256"`
	ContentType string `json:"contentType"`
	Etag string `json:"etag"`
	UpdatedAt string `json:"updatedAt"`
}

type FilesHeadInput struct {
	Op string `json:"op"`
	Bucket string `json:"bucket"`
	Key string `json:"key"`
}

type FilesHeadOutputValue struct {
	Key string `json:"key"`
	SizeBytes int64 `json:"sizeBytes"`
	Sha256 string `json:"sha256"`
	ContentType string `json:"contentType"`
	Etag string `json:"etag"`
	UpdatedAt string `json:"updatedAt"`
}

type FilesHeadOutput = *FilesHeadOutputValue

type FilesListInput struct {
	Op string `json:"op"`
	Bucket string `json:"bucket"`
	Prefix *string `json:"prefix,omitempty"`
	Limit *int64 `json:"limit,omitempty"`
	Cursor *string `json:"cursor,omitempty"`
}

type FilesListOutputItemsItem struct {
	Key string `json:"key"`
	SizeBytes int64 `json:"sizeBytes"`
	Sha256 string `json:"sha256"`
	ContentType string `json:"contentType"`
	Etag string `json:"etag"`
	UpdatedAt string `json:"updatedAt"`
}

type FilesListOutput struct {
	Items []FilesListOutputItemsItem `json:"items"`
	NextCursor *string `json:"nextCursor,omitempty"`
}

type FilesDeleteInput struct {
	Op string `json:"op"`
	Bucket string `json:"bucket"`
	Key string `json:"key"`
}

type FilesDeleteOutput struct {
	Deleted bool `json:"deleted"`
}

type QueuesSendInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Queue string `json:"queue"`
	Payload *json.RawMessage `json:"payload,omitempty"`
	DelaySeconds *float64 `json:"delaySeconds,omitempty"`
	DedupeKey *string `json:"dedupeKey,omitempty"`
}

type QueuesSendOutput struct {
	Id string `json:"id"`
	VisibleAt *string `json:"visibleAt,omitempty"`
	Deduplicated bool `json:"deduplicated"`
	State *string `json:"state,omitempty"`
}

type QueuesReceiveInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Queue string `json:"queue"`
	Max *int64 `json:"max,omitempty"`
	LeaseSeconds *float64 `json:"leaseSeconds,omitempty"`
}

type QueuesReceiveOutputMessagesItem struct {
	Id string `json:"id"`
	Queue string `json:"queue"`
	Payload json.RawMessage `json:"payload"`
	Attempt int64 `json:"attempt"`
	MaxAttempts int64 `json:"maxAttempts"`
	EnqueuedAt string `json:"enqueuedAt"`
	ExpiresAt string `json:"expiresAt"`
	Lease string `json:"lease"`
	Key *string `json:"key,omitempty"`
	LastError *string `json:"lastError,omitempty"`
}

type QueuesReceiveOutput struct {
	Messages []QueuesReceiveOutputMessagesItem `json:"messages"`
}

type QueuesAckInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Queue string `json:"queue"`
	Id string `json:"id"`
	Lease string `json:"lease"`
}

type QueuesAckOutput struct {
	Id string `json:"id"`
	Acked bool `json:"acked"`
}

type QueuesRetryInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Queue string `json:"queue"`
	Id string `json:"id"`
	Lease string `json:"lease"`
	DelaySeconds *float64 `json:"delaySeconds,omitempty"`
	Error *string `json:"error,omitempty"`
}

type QueuesRetryOutput struct {
	Id string `json:"id"`
	Retried bool `json:"retried"`
	Attempt *int64 `json:"attempt,omitempty"`
	VisibleAt *string `json:"visibleAt,omitempty"`
	DeadLettered *bool `json:"deadLettered,omitempty"`
	Reason *string `json:"reason,omitempty"`
	Attempts *int64 `json:"attempts,omitempty"`
}

type QueuesDeadLetterInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Queue string `json:"queue"`
	Id string `json:"id"`
	Lease string `json:"lease"`
	Reason *string `json:"reason,omitempty"`
}

type QueuesDeadLetterOutput struct {
	Id string `json:"id"`
	DeadLettered bool `json:"deadLettered"`
	Reason string `json:"reason"`
	Attempts int64 `json:"attempts"`
}

type QueuesExtendInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Queue string `json:"queue"`
	Id string `json:"id"`
	Lease string `json:"lease"`
	LeaseSeconds float64 `json:"leaseSeconds"`
}

type QueuesExtendOutput struct {
	Id string `json:"id"`
	Lease string `json:"lease"`
	ExpiresAt string `json:"expiresAt"`
}

type JobsScheduleInput struct {
	Op string `json:"op"`
	Export string `json:"export"`
	Payload *json.RawMessage `json:"payload,omitempty"`
	RunAt *json.RawMessage `json:"runAt,omitempty"`
	DelaySeconds *float64 `json:"delaySeconds,omitempty"`
	MaxAttempts *int64 `json:"maxAttempts,omitempty"`
	DedupeKey *string `json:"dedupeKey,omitempty"`
}

type JobsScheduleOutput struct {
	Id string `json:"id"`
	DueAt string `json:"dueAt"`
	Deduplicated bool `json:"deduplicated"`
}

type JobsCancelInput struct {
	Op string `json:"op"`
	Id string `json:"id"`
}

type JobsCancelOutput struct {
	Id string `json:"id"`
	Cancelled bool `json:"cancelled"`
	AlreadyCancelled bool `json:"alreadyCancelled"`
}

type JobsGetInput struct {
	Op string `json:"op"`
	Id string `json:"id"`
}

type JobsGetOutput struct {
	Id string `json:"id"`
	Export string `json:"export"`
	Payload json.RawMessage `json:"payload"`
	DueAt string `json:"dueAt"`
	State string `json:"state"`
	Attempts int64 `json:"attempts"`
	MaxAttempts int64 `json:"maxAttempts"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	DedupeKey *string `json:"dedupeKey,omitempty"`
	LastError *string `json:"lastError,omitempty"`
	FinishedAt *string `json:"finishedAt,omitempty"`
}

type AuthSessionInput struct {
	Op string `json:"op"`
}

type AuthSessionOutputUserValue struct {
	Id string `json:"id"`
	Email *string `json:"email,omitempty"`
}

type AuthSessionOutputTenantValue struct {
	Id string `json:"id"`
	ExternalId string `json:"externalId"`
	Slug *string `json:"slug,omitempty"`
}

type AuthSessionOutput struct {
	User *AuthSessionOutputUserValue `json:"user,omitempty"`
	Tenant *AuthSessionOutputTenantValue `json:"tenant,omitempty"`
}

type AuthFeatureInput struct {
	Op string `json:"op"`
	Key string `json:"key"`
}

type AuthFeatureOutput struct {
	Enabled bool `json:"enabled"`
}

type SecretsGetInput struct {
	Op string `json:"op"`
	Name string `json:"name"`
}

type SecretsGetOutput struct {
	Value string `json:"value"`
}
