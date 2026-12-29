package terrascale

import (
	"context"
	"net/http"
)

type DashboardClient struct {
	t         *transport
	projectID string
}

func (p *ProjectsClient) Dashboard(projectID string) *DashboardClient {
	return &DashboardClient{t: p.t, projectID: projectID}
}

func (d *DashboardClient) path(rest ...string) (string, error) {
	segments := make([]string, 0, len(rest)+3)
	segments = append(segments, "projects", d.projectID, "dashboard")
	segments = append(segments, rest...)
	return pathOf(segments...)
}

func (d *DashboardClient) GetDatabaseCapacity(ctx context.Context) (*DatabaseCapacity, error) {
	path, err := d.path("database-capacity")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DatabaseCapacity](ctx, d.t, &call{method: http.MethodGet, path: path})
}

func (d *DashboardClient) ListViews(ctx context.Context) (*DirectoryViewList, error) {
	path, err := d.path("views")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DirectoryViewList](ctx, d.t, &call{method: http.MethodGet, path: path})
}

func (d *DashboardClient) CreateView(ctx context.Context, name string, filter *DirectoryViewFilter) (*DirectoryView, error) {
	path, err := d.path("views")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DirectoryView](ctx, d.t, &call{
		method: http.MethodPost,
		path:   path,
		json:   SaveDirectoryViewRequest{Name: name, Filter: filter},
	})
}

func (d *DashboardClient) UpdateView(ctx context.Context, viewID, name string, filter *DirectoryViewFilter) (*DirectoryView, error) {
	path, err := d.path("views", viewID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DirectoryView](ctx, d.t, &call{
		method: http.MethodPut,
		path:   path,
		json:   SaveDirectoryViewRequest{Name: name, Filter: filter},
	})
}

func (d *DashboardClient) DeleteView(ctx context.Context, viewID string) (*DeletedResponse, error) {
	path, err := d.path("views", viewID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, d.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (d *DashboardClient) SetDefaultView(ctx context.Context, viewID string) (*DirectoryViewDefault, error) {
	path, err := d.path("default-view")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DirectoryViewDefault](ctx, d.t, &call{
		method: http.MethodPut,
		path:   path,
		json:   SetDefaultDirectoryViewRequest{ViewID: viewID},
	})
}

func (d *DashboardClient) ClearDefaultView(ctx context.Context) (*DirectoryViewDefault, error) {
	path, err := d.path("default-view")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DirectoryViewDefault](ctx, d.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (d *DashboardClient) GetPreferences(ctx context.Context) (*DashboardPreferenceState, error) {
	path, err := d.path("preferences")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DashboardPreferenceState](ctx, d.t, &call{method: http.MethodGet, path: path})
}

func (d *DashboardClient) PinDatabase(ctx context.Context, database string) (*DashboardPreferenceState, error) {
	path, err := d.path("preferences", "pins", database)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DashboardPreferenceState](ctx, d.t, &call{method: http.MethodPut, path: path, idem: true})
}

func (d *DashboardClient) UnpinDatabase(ctx context.Context, database string) (*DashboardPreferenceState, error) {
	path, err := d.path("preferences", "pins", database)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DashboardPreferenceState](ctx, d.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (d *DashboardClient) AddRecentDatabase(ctx context.Context, database string) (*DashboardPreferenceState, error) {
	path, err := d.path("preferences", "recents")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DashboardPreferenceState](ctx, d.t, &call{
		method: http.MethodPost,
		path:   path,
		json:   RecordRecentDatabaseRequest{Database: database},
	})
}

func (d *DashboardClient) ClearRecentDatabases(ctx context.Context) (*DashboardPreferenceState, error) {
	path, err := d.path("preferences", "recents")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DashboardPreferenceState](ctx, d.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (d *DashboardClient) SetFilter(ctx context.Context, filter DirectoryViewFilter) (*DashboardPreferenceState, error) {
	path, err := d.path("preferences", "filter")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DashboardPreferenceState](ctx, d.t, &call{
		method: http.MethodPut,
		path:   path,
		json:   filter,
		idem:   true,
	})
}

func (d *DashboardClient) ClearFilter(ctx context.Context) (*DashboardPreferenceState, error) {
	path, err := d.path("preferences", "filter")
	if err != nil {
		return nil, err
	}
	return fetchJSON[DashboardPreferenceState](ctx, d.t, &call{method: http.MethodDelete, path: path, idem: true})
}
