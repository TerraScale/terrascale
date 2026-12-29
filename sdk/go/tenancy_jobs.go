package terrascale

import (
	"context"
	"net/http"
	"strconv"
)

func (tc *TenancyClient) GetPersonalDatabase(ctx context.Context, app, userID string, opts *PersonalDatabaseOptions) (*DatabaseInfo, error) {
	path, err := tc.path("apps", app, "users", userID, "database")
	if err != nil {
		return nil, err
	}
	var q queryParams
	opts.apply(&q)
	return fetchJSON[DatabaseInfo](ctx, tc.t, &call{method: http.MethodGet, path: path, query: &q})
}

func (tc *TenancyClient) PersonalDB(ctx context.Context, app, userID string, opts *PersonalDatabaseOptions) (*Database, *DatabaseInfo, error) {
	info, err := tc.GetPersonalDatabase(ctx, app, userID, opts)
	if err != nil {
		return nil, nil, err
	}
	return tc.DB(*info), info, nil
}

func (tc *TenancyClient) ListProvisioningIssues(ctx context.Context, opts *PageOptions) (*ProvisioningIssuePage, error) {
	path, err := tc.path("tenancy", "issues")
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProvisioningIssuePage](ctx, tc.t, acctPageCall(path, opts))
}

func (tc *TenancyClient) RetryProvisioning(ctx context.Context, issueID string) (*ProvisioningIssue, error) {
	path, err := tc.path("tenancy", "issues", issueID, "retry")
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProvisioningIssue](ctx, tc.t, &call{method: http.MethodPost, path: path, json: struct{}{}})
}

func (tc *TenancyClient) CreateSchemaRolloutJob(ctx context.Context, input SchemaRolloutJobRequest) (*SchemaRolloutJob, error) {
	path, err := tc.path("schema-rollout-jobs")
	if err != nil {
		return nil, err
	}
	if input.Template == "" {
		return nil, validationError("Template is required.")
	}
	if input.Version < 1 {
		return nil, validationError("Version must be at least 1.")
	}
	if input.FromVersion != nil && *input.FromVersion > input.Version {
		return nil, validationError("FromVersion must not exceed Version " + strconv.Itoa(input.Version) + "; downgrades are not supported.")
	}
	if input.Preview == nil {
		input.Preview = Bool(true)
	}
	return fetchJSON[SchemaRolloutJob](ctx, tc.t, &call{method: http.MethodPost, path: path, json: input})
}

func (tc *TenancyClient) ListSchemaRolloutJobs(ctx context.Context, opts *PageOptions) (*SchemaRolloutJobPage, error) {
	path, err := tc.path("schema-rollout-jobs")
	if err != nil {
		return nil, err
	}
	return fetchJSON[SchemaRolloutJobPage](ctx, tc.t, acctPageCall(path, opts))
}

func (tc *TenancyClient) ControlSchemaRolloutJob(ctx context.Context, jobID string, action SchemaRolloutJobAction) (*SchemaRolloutJob, error) {
	switch action {
	case SchemaRolloutJobPause, SchemaRolloutJobResume, SchemaRolloutJobRetry:
	default:
		return nil, validationError("action must be pause, resume or retry.")
	}
	path, err := tc.path("schema-rollout-jobs", jobID, string(action))
	if err != nil {
		return nil, err
	}
	return fetchJSON[SchemaRolloutJob](ctx, tc.t, &call{method: http.MethodPost, path: path, json: struct{}{}})
}

func (tc *TenancyClient) PauseSchemaRolloutJob(ctx context.Context, jobID string) (*SchemaRolloutJob, error) {
	return tc.ControlSchemaRolloutJob(ctx, jobID, SchemaRolloutJobPause)
}

func (tc *TenancyClient) ResumeSchemaRolloutJob(ctx context.Context, jobID string) (*SchemaRolloutJob, error) {
	return tc.ControlSchemaRolloutJob(ctx, jobID, SchemaRolloutJobResume)
}

func (tc *TenancyClient) RetrySchemaRolloutJob(ctx context.Context, jobID string) (*SchemaRolloutJob, error) {
	return tc.ControlSchemaRolloutJob(ctx, jobID, SchemaRolloutJobRetry)
}

func (tc *TenancyClient) ResolveDatabases(ctx context.Context, names []string) (*DatabaseDirectoryPage, error) {
	path, err := tc.path("database-directory", "resolve")
	if err != nil {
		return nil, err
	}
	if len(names) > MaxResolveDatabases {
		return nil, validationError("ResolveDatabases accepts at most " + strconv.Itoa(MaxResolveDatabases) + " names; got " + strconv.Itoa(len(names)) + ".")
	}
	body := DatabaseHandlesRequest{Names: names}
	if body.Names == nil {
		body.Names = []string{}
	}
	return fetchJSON[DatabaseDirectoryPage](ctx, tc.t, &call{method: http.MethodPost, path: path, json: body, idem: true})
}
