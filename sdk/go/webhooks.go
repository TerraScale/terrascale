package terrascale

import (
	"context"
	"net/http"
	"strconv"
)

const defaultDeliveriesLimit = 50

const (
	WebhookEventDocumentCreated   = "document.created"
	WebhookEventDocumentUpdated   = "document.updated"
	WebhookEventDocumentDeleted   = "document.deleted"
	WebhookEventFileUploaded      = "file.uploaded"
	WebhookEventFileDeleted       = "file.deleted"
	WebhookEventBackupCompleted   = "backup.completed"
	WebhookEventBackupFailed      = "backup.failed"
	WebhookEventBackupRestored    = "backup.restored"
	WebhookEventBackupDeleted     = "backup.deleted"
	WebhookEventDatabaseCreated   = "database.created"
	WebhookEventDatabaseDeleted   = "database.deleted"
	WebhookEventCollectionCreated = "collection.created"
	WebhookEventCollectionDeleted = "collection.deleted"
	WebhookEventProjectDeleted    = "project.deleted"
	WebhookEventBillingUpdated    = "billing.updated"
	WebhookEventUsageThreshold    = "usage.threshold"
	WebhookEventPing              = "webhook.ping"
)

func DatabaseScopedWebhookEvents() []string {
	return []string{
		WebhookEventDocumentCreated,
		WebhookEventDocumentUpdated,
		WebhookEventDocumentDeleted,
		WebhookEventCollectionCreated,
		WebhookEventCollectionDeleted,
		WebhookEventBackupCompleted,
		WebhookEventBackupFailed,
		WebhookEventBackupRestored,
		WebhookEventBackupDeleted,
		WebhookEventDatabaseDeleted,
	}
}

const (
	WebhookDeliveryStatusPending   = "pending"
	WebhookDeliveryStatusRetrying  = "retrying"
	WebhookDeliveryStatusDelivered = "delivered"
	WebhookDeliveryStatusFailed    = "failed"
)

type ListDeliveriesOptions struct {
	Limit  *int
	Before string
}

func (o *ListDeliveriesOptions) query() *queryParams {
	limit := defaultDeliveriesLimit
	before := ""
	if o != nil {
		if o.Limit != nil {
			limit = *o.Limit
		}
		before = o.Before
	}
	q := &queryParams{pairs: make([]string, 0, 4)}
	q.pairs = append(q.pairs, "limit", strconv.Itoa(limit))
	q.add("before", before)
	return q
}

type WebhooksClient struct {
	t         *transport
	projectID string
}

func (c *Client) Webhooks(projectID string) *WebhooksClient {
	return &WebhooksClient{t: c.t, projectID: projectID}
}

func (w *WebhooksClient) ProjectID() string {
	return w.projectID
}

func (w *WebhooksClient) ProjectInferred() bool {
	return w.projectID == ""
}

func (w *WebhooksClient) path(rest ...string) (string, error) {
	segments := make([]string, 0, len(rest)+1)
	segments = append(segments, "webhooks")
	segments = append(segments, rest...)
	return scopedPath(w.projectID, segments...)
}

type createWebhookBody struct {
	URL         string   `json:"url"`
	Events      []string `json:"events"`
	Description *string  `json:"description,omitempty"`
	Enabled     *bool    `json:"enabled,omitempty"`
	Database    *string  `json:"database,omitempty"`
}

type updateWebhookBody struct {
	URL         *string   `json:"url,omitempty"`
	Events      *[]string `json:"events,omitempty"`
	Enabled     *bool     `json:"enabled,omitempty"`
	Description *string   `json:"description,omitempty"`
}

var emptyEvents = []string{}

func (w *WebhooksClient) Create(ctx context.Context, input CreateWebhookRequest) (*CreatedWebhookResponse, error) {
	path, err := w.path()
	if err != nil {
		return nil, err
	}
	events := input.Events
	if events == nil {
		events = emptyEvents
	}
	body := createWebhookBody{URL: input.URL, Events: events, Description: input.Description, Enabled: input.Enabled, Database: input.Database}
	return fetchJSON[CreatedWebhookResponse](ctx, w.t, &call{method: http.MethodPost, path: path, json: body})
}

func (w *WebhooksClient) List(ctx context.Context) ([]WebhookInfo, error) {
	path, err := w.path()
	if err != nil {
		return nil, err
	}
	items, _, err := fetchArrayField[WebhookInfo](ctx, w.t, &call{method: http.MethodGet, path: path}, "webhooks", "a")
	return items, err
}

func (w *WebhooksClient) Get(ctx context.Context, webhookID string) (*WebhookInfo, error) {
	path, err := w.path(webhookID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[WebhookInfo](ctx, w.t, &call{method: http.MethodGet, path: path})
}

func (w *WebhooksClient) Update(ctx context.Context, webhookID string, input UpdateWebhookRequest) (*WebhookInfo, error) {
	path, err := w.path(webhookID)
	if err != nil {
		return nil, err
	}
	body := updateWebhookBody{URL: input.URL, Enabled: input.Enabled, Description: input.Description}
	if input.Events != nil {
		events := input.Events
		body.Events = &events
	}
	return fetchJSON[WebhookInfo](ctx, w.t, &call{method: http.MethodPatch, path: path, json: body})
}

func (w *WebhooksClient) Delete(ctx context.Context, webhookID string) (*WebhookDeletedResponse, error) {
	path, err := w.path(webhookID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[WebhookDeletedResponse](ctx, w.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (w *WebhooksClient) Test(ctx context.Context, webhookID string) (*WebhookDeliveryInfo, error) {
	path, err := w.path(webhookID, "test")
	if err != nil {
		return nil, err
	}
	return fetchJSON[WebhookDeliveryInfo](ctx, w.t, &call{method: http.MethodPost, path: path})
}

func (w *WebhooksClient) ListDeliveries(ctx context.Context, webhookID string, opts *ListDeliveriesOptions) ([]WebhookDeliveryInfo, error) {
	if opts != nil && opts.Limit != nil && *opts.Limit <= 0 {
		return nil, validationError("ListDeliveriesOptions.Limit must be greater than zero.")
	}
	path, err := w.path(webhookID, "deliveries")
	if err != nil {
		return nil, err
	}
	items, _, err := fetchArrayField[WebhookDeliveryInfo](ctx, w.t, &call{method: http.MethodGet, path: path, query: opts.query()}, "deliveries", "a")
	return items, err
}

func (w *WebhooksClient) ListDeliveriesPage(ctx context.Context, webhookID string, opts *ListDeliveriesOptions) (*Page[WebhookDeliveryInfo], error) {
	if opts != nil && opts.Limit != nil && *opts.Limit <= 0 {
		return nil, validationError("ListDeliveriesOptions.Limit must be greater than zero.")
	}
	path, err := w.path(webhookID, "deliveries")
	if err != nil {
		return nil, err
	}
	return fetchPage[WebhookDeliveryInfo](ctx, w.t, &call{method: http.MethodGet, path: path, query: opts.query()}, "deliveries")
}

func (w *WebhooksClient) RotateSecret(ctx context.Context, webhookID string) (*RotatedWebhookSecretResponse, error) {
	path, err := w.path(webhookID, "rotate-secret")
	if err != nil {
		return nil, err
	}
	return fetchJSON[RotatedWebhookSecretResponse](ctx, w.t, &call{method: http.MethodPost, path: path})
}

func (w *WebhooksClient) Redeliver(ctx context.Context, webhookID, deliveryID string) (*WebhookDeliveryInfo, error) {
	path, err := w.path(webhookID, "deliveries", deliveryID, "redeliver")
	if err != nil {
		return nil, err
	}
	return fetchJSON[WebhookDeliveryInfo](ctx, w.t, &call{method: http.MethodPost, path: path})
}
