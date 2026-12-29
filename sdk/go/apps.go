package terrascale

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"net/http"
	"strconv"
	"strings"
)

type AppsClient struct {
	t *transport
}

func (c *Client) Apps() *AppsClient {
	return &AppsClient{t: c.t}
}

func (a *AppsClient) List(ctx context.Context, projectID string) (*HostedAppList, error) {
	path, err := pathOf("projects", projectID, "apps")
	if err != nil {
		return nil, err
	}
	return fetchJSON[HostedAppList](ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppsClient) Get(ctx context.Context, projectID, app string) (*HostedAppInfo, error) {
	path, err := pathOf("projects", projectID, "apps", app)
	if err != nil {
		return nil, err
	}
	return fetchJSON[HostedAppInfo](ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppsClient) Deploy(ctx context.Context, projectID, app string, req DeployAppRequest) (*HostedAppInfo, error) {
	path, err := pathOf("projects", projectID, "apps", app, "deploy")
	if err != nil {
		return nil, err
	}
	return fetchJSON[HostedAppInfo](ctx, a.t, &call{method: http.MethodPost, path: path, json: req.Compressed()})
}

func (a *AppsClient) Rollback(ctx context.Context, projectID, app string, req RollbackAppRequest) (*HostedAppInfo, error) {
	path, err := pathOf("projects", projectID, "apps", app, "rollback")
	if err != nil {
		return nil, err
	}
	return fetchJSON[HostedAppInfo](ctx, a.t, &call{method: http.MethodPost, path: path, json: req})
}

func (a *AppsClient) Invoke(ctx context.Context, projectID, app string, req InvokeAppRequest) (*InvokeAppResponse, error) {
	path, err := pathOf("projects", projectID, "apps", app, "invoke")
	if err != nil {
		return nil, err
	}
	return fetchJSON[InvokeAppResponse](ctx, a.t, &call{method: http.MethodPost, path: path, json: req})
}

func (a *AppsClient) Delete(ctx context.Context, projectID, app string) (*DeletedResponse, error) {
	path, err := pathOf("projects", projectID, "apps", app)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, a.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (a *AppsClient) ListDomains(ctx context.Context, projectID string) (json.RawMessage, error) {
	path, err := pathOf("projects", projectID, "app-domains")
	if err != nil {
		return nil, err
	}
	return fetchRawJSON(ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppsClient) CreateDomain(ctx context.Context, projectID, host, mountPath, app string) (json.RawMessage, error) {
	if strings.TrimSpace(host) == "" {
		return nil, validationError("host must not be empty.")
	}
	if strings.TrimSpace(mountPath) == "" {
		return nil, validationError("path must not be empty.")
	}
	if strings.TrimSpace(app) == "" {
		return nil, validationError("app must not be empty.")
	}
	path, err := pathOf("projects", projectID, "app-domains")
	if err != nil {
		return nil, err
	}
	body := AddAppDomainRequest{Host: host, Path: mountPath, App: app}
	return fetchRawJSON(ctx, a.t, &call{method: http.MethodPost, path: path, json: body})
}

func (a *AppsClient) VerifyDomain(ctx context.Context, projectID, id string) (json.RawMessage, error) {
	path, err := pathOf("projects", projectID, "app-domains", id, "verify")
	if err != nil {
		return nil, err
	}
	return fetchRawJSON(ctx, a.t, &call{method: http.MethodPost, path: path})
}

func (a *AppsClient) DeleteDomain(ctx context.Context, projectID, id string) (json.RawMessage, error) {
	path, err := pathOf("projects", projectID, "app-domains", id)
	if err != nil {
		return nil, err
	}
	return fetchRawJSON(ctx, a.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (a *AppsClient) ListContainers(ctx context.Context, projectID string) (json.RawMessage, error) {
	path, err := pathOf("projects", projectID, "containers")
	if err != nil {
		return nil, err
	}
	return fetchRawJSON(ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppsClient) DeployContainer(ctx context.Context, projectID, service, image string, expectedVersion int64) (json.RawMessage, error) {
	if strings.TrimSpace(image) == "" {
		return nil, validationError("image must not be empty.")
	}
	path, err := pathOf("projects", projectID, "containers", service, "deploy")
	if err != nil {
		return nil, err
	}
	op := "deploy/" + projectID + "/" + service + "/" + strconv.FormatInt(expectedVersion, 10) + "/" + image
	body := DeployContainerRequest{Image: image, ExpectedVersion: expectedVersion}
	return fetchRawJSON(ctx, a.t, &call{
		method:  http.MethodPost,
		path:    path,
		json:    body,
		headers: idempotencyHeaders(op),
	})
}

func (a *AppsClient) GetContainer(ctx context.Context, projectID, service string) (json.RawMessage, error) {
	path, err := pathOf("projects", projectID, "containers", service)
	if err != nil {
		return nil, err
	}
	return fetchRawJSON(ctx, a.t, &call{method: http.MethodGet, path: path})
}

func (a *AppsClient) RollbackContainer(ctx context.Context, projectID, service string, expectedVersion int64, toVersion *int64) (json.RawMessage, error) {
	path, err := pathOf("projects", projectID, "containers", service, "rollback")
	if err != nil {
		return nil, err
	}
	toText := ""
	if toVersion != nil {
		toText = strconv.FormatInt(*toVersion, 10)
	}
	op := "rollback/" + projectID + "/" + service + "/" + strconv.FormatInt(expectedVersion, 10) + "/" + toText
	body := RollbackContainerRequest{ExpectedVersion: expectedVersion, ToVersion: toVersion}
	return fetchRawJSON(ctx, a.t, &call{
		method:  http.MethodPost,
		path:    path,
		json:    body,
		headers: idempotencyHeaders(op),
	})
}

func (a *AppsClient) GetContainerUsage(ctx context.Context, projectID string) (json.RawMessage, error) {
	path, err := pathOf("projects", projectID, "containers", "usage")
	if err != nil {
		return nil, err
	}
	return fetchRawJSON(ctx, a.t, &call{method: http.MethodGet, path: path})
}

func fetchRawJSON(ctx context.Context, t *transport, c *call) (json.RawMessage, error) {
	var raw json.RawMessage
	if err := t.do(ctx, c, &raw); err != nil {
		return nil, err
	}
	return raw, nil
}

func idempotencyHeaders(operation string) http.Header {
	sum := sha256.Sum256([]byte(operation))
	return http.Header{"Idempotency-Key": []string{hex.EncodeToString(sum[:])}}
}
