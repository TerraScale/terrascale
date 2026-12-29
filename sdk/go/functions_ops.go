package terrascale

import (
	"context"
	"net/http"
	"time"
)

func (f *FunctionsClient) ListInvocations(ctx context.Context, projectID, fn string, opts *FunctionInvocationListOptions) (*Page[FunctionInvocationSummary], error) {
	path, err := pathOf("projects", projectID, "functions", fn, "invocations")
	if err != nil {
		return nil, err
	}
	var q queryParams
	env := ""
	rawLimit := 0
	if opts != nil {
		env = opts.Environment
		q.add("status", string(opts.Status))
		q.add("trigger", string(opts.Trigger))
		q.add("handler", opts.Handler)
		q.addInt("version", opts.Version)
		if !opts.From.IsZero() {
			q.add("from", opts.From.UTC().Format(time.RFC3339Nano))
		}
		if !opts.To.IsZero() {
			q.add("to", opts.To.UTC().Format(time.RFC3339Nano))
		}
		q.add("cursor", opts.Cursor)
		rawLimit = opts.Limit
	}
	q.add("environment", functionEnv(env))
	limit, err := functionLimit(rawLimit)
	if err != nil {
		return nil, err
	}
	q.add("limit", limit)
	return fetchPage[FunctionInvocationSummary](ctx, f.t, &call{method: http.MethodGet, path: path, query: &q}, "items")
}

func (f *FunctionsClient) GetInvocation(ctx context.Context, projectID, fn, invocation string) (*FunctionInvocationDetail, error) {
	path, err := pathOf("projects", projectID, "functions", fn, "invocations", invocation)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionInvocationDetail](ctx, f.t, &call{method: http.MethodGet, path: path})
}

func (f *FunctionsClient) GetMetrics(ctx context.Context, projectID, fn string, opts FunctionMetricsOptions) (*FunctionMetrics, error) {
	if opts.Range == "" {
		return nil, validationError("range must not be empty.")
	}
	path, err := pathOf("projects", projectID, "functions", fn, "metrics")
	if err != nil {
		return nil, err
	}
	var q queryParams
	q.add("range", string(opts.Range))
	q.add("environment", functionEnv(opts.Environment))
	q.add("handler", opts.Handler)
	q.addInt("version", opts.Version)
	return fetchJSON[FunctionMetrics](ctx, f.t, &call{method: http.MethodGet, path: path, query: &q})
}

func (f *FunctionsClient) ListIssues(ctx context.Context, projectID, fn string, opts *PageOptions) (*Page[FunctionIssue], error) {
	path, err := pathOf("projects", projectID, "functions", fn, "issues")
	if err != nil {
		return nil, err
	}
	cursor, limit, err := pageOptionsLimit(opts)
	if err != nil {
		return nil, err
	}
	var q queryParams
	q.add("cursor", cursor)
	q.add("limit", limit)
	return fetchPage[FunctionIssue](ctx, f.t, &call{method: http.MethodGet, path: path, query: &q}, "items")
}

func (f *FunctionsClient) ListEnvironments(ctx context.Context, projectID string) (*Page[FunctionEnvironmentInfo], error) {
	path, err := pathOf("projects", projectID, "function-environments")
	if err != nil {
		return nil, err
	}
	return fetchPage[FunctionEnvironmentInfo](ctx, f.t, &call{method: http.MethodGet, path: path}, "items")
}

func (f *FunctionsClient) CreateEnvironment(ctx context.Context, projectID string, req CreateFunctionEnvironmentRequest) (*FunctionEnvironmentInfo, error) {
	path, err := pathOf("projects", projectID, "function-environments")
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionEnvironmentInfo](ctx, f.t, &call{method: http.MethodPost, path: path, json: req})
}

func (f *FunctionsClient) UpdateProjectEnvironment(ctx context.Context, projectID, environment string, req UpdateFunctionEnvironmentSettingsRequest) (*FunctionEnvironmentInfo, error) {
	path, err := pathOf("projects", projectID, "function-environments", environment)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionEnvironmentInfo](ctx, f.t, &call{method: http.MethodPatch, path: path, json: req})
}

func (f *FunctionsClient) DeleteEnvironment(ctx context.Context, projectID, environment string) (*FunctionDeletedName, error) {
	path, err := pathOf("projects", projectID, "function-environments", environment)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionDeletedName](ctx, f.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (f *FunctionsClient) ListSecrets(ctx context.Context, projectID, environment string) (*Page[FunctionSecret], error) {
	path, err := pathOf("projects", projectID, "function-secrets")
	if err != nil {
		return nil, err
	}
	var q queryParams
	q.add("environment", functionEnv(environment))
	return fetchPage[FunctionSecret](ctx, f.t, &call{method: http.MethodGet, path: path, query: &q}, "items")
}

func (f *FunctionsClient) SetSecret(ctx context.Context, projectID, environment, name string, req PutFunctionSecretRequest) (*FunctionSecret, error) {
	path, err := pathOf("projects", projectID, "function-secrets", environment, name)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionSecret](ctx, f.t, &call{method: http.MethodPut, path: path, json: req})
}

func (f *FunctionsClient) DeleteSecret(ctx context.Context, projectID, environment, name string) (*FunctionDeletedName, error) {
	path, err := pathOf("projects", projectID, "function-secrets", environment, name)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionDeletedName](ctx, f.t, &call{method: http.MethodDelete, path: path, idem: true})
}
