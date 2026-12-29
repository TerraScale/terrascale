package terrascale

import "net/http"

type BucketInfo struct {
	ID        string `json:"id"`
	ProjectID string `json:"projectId"`
	Name      string `json:"name"`
	CreatedAt string `json:"createdAt"`
}

type ObjectInfo struct {
	ID          string `json:"id"`
	BucketID    string `json:"bucketId"`
	Key         string `json:"key"`
	ContentType string `json:"contentType"`
	SizeBytes   int64  `json:"sizeBytes"`
	SHA256      string `json:"sha256"`
	UpdatedAt   string `json:"updatedAt"`
}

type ObjectMetadata struct {
	Key                string
	Status             int
	NotModified        bool
	ContentType        string
	ContentLength      int64
	ContentDisposition string
	ETag               string
	LastModified       string
	SHA256             string
	Header             http.Header
}

type CreateWebhookRequest struct {
	URL         string   `json:"url"`
	Events      []string `json:"events"`
	Description *string  `json:"description,omitempty"`
	Enabled     *bool    `json:"enabled,omitempty"`
	Database    *string  `json:"database,omitempty"`
}

type UpdateWebhookRequest struct {
	URL         *string  `json:"url,omitempty"`
	Events      []string `json:"events,omitempty"`
	Enabled     *bool    `json:"enabled,omitempty"`
	Description *string  `json:"description,omitempty"`
}

type WebhookInfo struct {
	ID           string   `json:"id"`
	ProjectID    string   `json:"projectId"`
	URL          string   `json:"url"`
	SecretPrefix string   `json:"secretPrefix"`
	Events       []string `json:"events"`
	Enabled      bool     `json:"enabled"`
	Description  *string  `json:"description,omitempty"`
	CreatedAt    string   `json:"createdAt"`
	UpdatedAt    string   `json:"updatedAt"`
	Database     *string  `json:"database,omitempty"`
}

type CreatedWebhookResponse struct {
	ID           string   `json:"id"`
	ProjectID    string   `json:"projectId"`
	URL          string   `json:"url"`
	Secret       string   `json:"secret"`
	SecretPrefix string   `json:"secretPrefix"`
	Events       []string `json:"events"`
	Enabled      bool     `json:"enabled"`
	Description  *string  `json:"description,omitempty"`
	CreatedAt    string   `json:"createdAt"`
	UpdatedAt    string   `json:"updatedAt"`
	Database     *string  `json:"database,omitempty"`
}

type WebhookDeliveryInfo struct {
	ID             string  `json:"id"`
	WebhookID      string  `json:"webhookId"`
	ProjectID      string  `json:"projectId"`
	EventID        string  `json:"eventId"`
	EventType      string  `json:"eventType"`
	Status         string  `json:"status"`
	AttemptCount   int     `json:"attemptCount"`
	MaxAttempts    int     `json:"maxAttempts"`
	LastStatusCode *int    `json:"lastStatusCode,omitempty"`
	LastError      *string `json:"lastError,omitempty"`
	LastDurationMs *int64  `json:"lastDurationMs,omitempty"`
	NextAttemptAt  *string `json:"nextAttemptAt,omitempty"`
	DeliveredAt    *string `json:"deliveredAt,omitempty"`
	CreatedAt      string  `json:"createdAt"`
}

type WebhookDeletedResponse struct {
	ID      string `json:"id"`
	Deleted bool   `json:"deleted"`
}

type RotatedWebhookSecretResponse struct {
	ID                      string `json:"id"`
	Secret                  string `json:"secret"`
	SecretPrefix            string `json:"secretPrefix"`
	PreviousSecretExpiresAt string `json:"previousSecretExpiresAt"`
}
