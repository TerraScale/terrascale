package terrascale

import (
	"context"
	"net/http"
)

type AnalyticsClient struct {
	t *transport
}

func (c *Client) Analytics() *AnalyticsClient {
	return &AnalyticsClient{t: c.t}
}

type AnalyticsOptions struct {
	Range    AnalyticsRange
	Database string
}

type MetricsSummaryOptions struct {
	Range AnalyticsRange
}

func (a *AnalyticsClient) GetAnalytics(ctx context.Context, projectID string, opts *AnalyticsOptions) (*ProjectAnalytics, error) {
	path, err := scopedPath(projectID, "analytics")
	if err != nil {
		return nil, err
	}
	c := &call{method: http.MethodGet, path: path}
	if opts != nil {
		var q queryParams
		q.add("range", string(opts.Range))
		q.add("database", opts.Database)
		c.query = &q
	}
	return fetchJSON[ProjectAnalytics](ctx, a.t, c)
}

func (a *AnalyticsClient) GetMetricsSummary(ctx context.Context, projectID string, opts *MetricsSummaryOptions) (*MetricsSummary, error) {
	path, err := scopedPath(projectID, "metrics", "summary")
	if err != nil {
		return nil, err
	}
	c := &call{method: http.MethodGet, path: path}
	if opts != nil {
		var q queryParams
		q.add("range", string(opts.Range))
		c.query = &q
	}
	return fetchJSON[MetricsSummary](ctx, a.t, c)
}

type DiscoveryClient struct {
	t *transport
}

func (c *Client) Discovery() *DiscoveryClient {
	return &DiscoveryClient{t: c.t}
}

func (d *DiscoveryClient) Health(ctx context.Context) (*HealthResponse, error) {
	return fetchJSON[HealthResponse](ctx, d.t, &call{method: http.MethodGet, path: "/health"})
}

func (d *DiscoveryClient) Ready(ctx context.Context) (*HealthResponse, error) {
	return fetchJSON[HealthResponse](ctx, d.t, &call{method: http.MethodGet, path: "/ready"})
}

func (d *DiscoveryClient) Discovery(ctx context.Context) (*DiscoveryResponse, error) {
	return fetchJSON[DiscoveryResponse](ctx, d.t, &call{method: http.MethodGet, path: "/discovery"})
}

func (d *DiscoveryClient) Regions(ctx context.Context) ([]RegionPeer, error) {
	var out []RegionPeer
	if err := d.t.do(ctx, &call{method: http.MethodGet, path: "/regions"}, &out); err != nil {
		return nil, err
	}
	return out, nil
}

func (d *DiscoveryClient) OpenIDConfiguration(ctx context.Context) (*OpenIdConfiguration, error) {
	return fetchJSON[OpenIdConfiguration](ctx, d.t, &call{method: http.MethodGet, path: "/.well-known/openid-configuration"})
}

func (d *DiscoveryClient) JWKS(ctx context.Context) (*JsonWebKeySet, error) {
	return fetchJSON[JsonWebKeySet](ctx, d.t, &call{method: http.MethodGet, path: "/.well-known/jwks.json"})
}

type DatabasesClient struct {
	t *transport
}

func (c *Client) Databases() *DatabasesClient {
	return &DatabasesClient{t: c.t}
}

func (d *DatabasesClient) List(ctx context.Context, opts *PageOptions) ([]DatabaseInfo, error) {
	return fetchItems[DatabaseInfo](ctx, d.t, acctPageCall("/databases", opts))
}

func (d *DatabasesClient) ListPage(ctx context.Context, opts *PageOptions) (*Page[DatabaseInfo], error) {
	return fetchPage[DatabaseInfo](ctx, d.t, acctPageCall("/databases", opts), "items")
}

func (d *DatabasesClient) Create(ctx context.Context, name string, opts ...CreateDatabaseOptions) (*DatabaseInfo, error) {
	return fetchJSON[DatabaseInfo](ctx, d.t, &call{method: http.MethodPost, path: "/databases", json: createDatabaseBody(name, opts)})
}

func (d *DatabasesClient) SetConsistency(ctx context.Context, name string, consistency DatabaseConsistency) (*DatabaseInfo, error) {
	path, err := pathOf("databases", name)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DatabaseInfo](ctx, d.t, &call{method: http.MethodPatch, path: path, json: map[string]any{"consistency": consistency}, idem: true})
}

func (d *DatabasesClient) Get(ctx context.Context, name string) (*DatabaseDetails, error) {
	path, err := pathOf("databases", name)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DatabaseDetails](ctx, d.t, &call{method: http.MethodGet, path: path})
}

func (d *DatabasesClient) Delete(ctx context.Context, name string) (*DeletedResponse, error) {
	path, err := pathOf("databases", name)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, d.t, &call{method: http.MethodDelete, path: path, idem: true})
}
