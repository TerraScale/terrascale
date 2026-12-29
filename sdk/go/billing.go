package terrascale

import (
	"context"
	"net/http"
)

type BillingClient struct {
	t *transport
}

func (c *Client) Billing() *BillingClient {
	return &BillingClient{t: c.t}
}

func (b *BillingClient) Plans(ctx context.Context) ([]BillingPlan, error) {
	return fetchItems[BillingPlan](ctx, b.t, &call{method: http.MethodGet, path: "/billing/plans"})
}

func (b *BillingClient) ListProviders(ctx context.Context) ([]PaymentProviderInfo, error) {
	return fetchItems[PaymentProviderInfo](ctx, b.t, &call{method: http.MethodGet, path: "/billing/providers"})
}

func (b *BillingClient) Subscription(ctx context.Context) (*BillingSubscription, error) {
	return fetchJSON[BillingSubscription](ctx, b.t, &call{method: http.MethodGet, path: "/billing/subscription"})
}

func (b *BillingClient) Checkout(ctx context.Context, in CheckoutRequest) (*CheckoutSession, error) {
	return fetchJSON[CheckoutSession](ctx, b.t, &call{method: http.MethodPost, path: "/billing/checkout", json: &in})
}

func (b *BillingClient) Portal(ctx context.Context, in BillingPortalRequest) (*BillingPortalSession, error) {
	return fetchJSON[BillingPortalSession](ctx, b.t, &call{method: http.MethodPost, path: "/billing/portal", json: &in})
}

func (b *BillingClient) SetRequestBudget(ctx context.Context, in SetRequestBudget) (*RequestBudget, error) {
	return fetchJSON[RequestBudget](ctx, b.t, &call{method: http.MethodPost, path: "/billing/request-budget", json: &in})
}

func (b *BillingClient) SetStorageBudget(ctx context.Context, in SetStorageBudget) (*StorageBudget, error) {
	return fetchJSON[StorageBudget](ctx, b.t, &call{method: http.MethodPost, path: "/billing/storage-budget", json: &in})
}

func (b *BillingClient) GetAccountUsage(ctx context.Context) (*AccountUsage, error) {
	return fetchJSON[AccountUsage](ctx, b.t, &call{method: http.MethodGet, path: "/billing/usage"})
}

func (b *BillingClient) UsageForCurrentProject(ctx context.Context) (*ProjectUsage, error) {
	return fetchJSON[ProjectUsage](ctx, b.t, &call{method: http.MethodGet, path: "/usage"})
}

func (b *BillingClient) Usage(ctx context.Context, projectID string) (*ProjectUsage, error) {
	path, err := scopedPath(projectID, "usage")
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProjectUsage](ctx, b.t, &call{method: http.MethodGet, path: path})
}

func (b *BillingClient) ListProjectPlanOverrides(ctx context.Context) ([]ProjectPlanOverrideInfo, error) {
	return fetchItems[ProjectPlanOverrideInfo](ctx, b.t, &call{method: http.MethodGet, path: "/billing/project-plans"})
}

func (b *BillingClient) GetProjectPlanOverride(ctx context.Context, projectID string) (*ProjectPlanOverrideInfo, error) {
	path, err := pathOf("billing", "project-plans", projectID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProjectPlanOverrideInfo](ctx, b.t, &call{method: http.MethodGet, path: path})
}

func (b *BillingClient) SetProjectPlanOverride(ctx context.Context, projectID string, req SetProjectPlanRequest) (*ProjectPlanOverrideInfo, error) {
	path, err := pathOf("billing", "project-plans", projectID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProjectPlanOverrideInfo](ctx, b.t, &call{method: http.MethodPut, path: path, json: &req, idem: true})
}

func (b *BillingClient) ClearProjectPlanOverride(ctx context.Context, projectID string) error {
	path, err := pathOf("billing", "project-plans", projectID)
	if err != nil {
		return err
	}
	return b.t.do(ctx, &call{method: http.MethodDelete, path: path, idem: true}, nil)
}
