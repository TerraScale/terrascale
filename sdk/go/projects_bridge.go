package terrascale

import "context"

func (p *ProjectsClient) DB(projectID, database string) *Database {
	return newDatabase(p.t, projectID, database)
}

func (p *ProjectsClient) Files(projectID string) *FilesClient {
	return &FilesClient{t: p.t, projectID: projectID}
}

func (p *ProjectsClient) Webhooks(projectID string) *WebhooksClient {
	return &WebhooksClient{t: p.t, projectID: projectID}
}

func (p *ProjectsClient) Subscribe(ctx context.Context, projectID string, opts *SubscribeOptions) (*CollectionSubscription[Document], error) {
	return SubscribeProject[Document](ctx, p, projectID, opts)
}

func SubscribeProject[T any](ctx context.Context, p *ProjectsClient, projectID string, opts *SubscribeOptions) (*CollectionSubscription[T], error) {
	path, err := pathOf("projects", projectID, "events")
	if err != nil {
		return nil, err
	}
	return subscribeTo[T](ctx, p.t, path, opts, false), nil
}

func (d *DatabasesClient) DB(name string) *Database {
	return newDatabase(d.t, "", name)
}
