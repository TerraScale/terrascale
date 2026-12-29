package terrascale

import (
	"context"
	"net/http"
)

type ListAuditLogsOptions struct {
	Limit        *int
	Cursor       string
	Action       string
	ActionPrefix string
}

func (p *ProjectsClient) ListMembers(ctx context.Context, projectID string) (*ProjectMembersResponse, error) {
	path, err := pathOf("projects", projectID, "members")
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProjectMembersResponse](ctx, p.t, &call{method: http.MethodGet, path: path})
}

func (p *ProjectsClient) InviteMember(ctx context.Context, projectID, email string, role AssignableProjectRole) (*CreatedProjectInviteResponse, error) {
	if role == ProjectRoleOwner {
		return nil, validationError("owner role cannot be assigned via invite.")
	}
	path, err := pathOf("projects", projectID, "members", "invite")
	if err != nil {
		return nil, err
	}
	body := acctFieldsBody("email", email, "role", string(role))
	return fetchJSON[CreatedProjectInviteResponse](ctx, p.t, &call{method: http.MethodPost, path: path, json: body})
}

func (p *ProjectsClient) AcceptInvite(ctx context.Context, token string) (*AcceptedProjectInviteResponse, error) {
	body := acctFieldsBody("token", token)
	return fetchJSON[AcceptedProjectInviteResponse](ctx, p.t, &call{method: http.MethodPost, path: "/projects/invites/accept", json: body})
}

func (p *ProjectsClient) PreviewInvite(ctx context.Context, token string) (*ProjectInvitePreview, error) {
	body := acctFieldsBody("token", token)
	return fetchJSON[ProjectInvitePreview](ctx, p.t, &call{method: http.MethodPost, path: "/projects/invites/preview", json: body, idem: true})
}

func (p *ProjectsClient) PreviewRemoveMember(ctx context.Context, projectID, userID string) (*RemovedProjectMemberResponse, error) {
	path, err := pathOf("projects", projectID, "members", userID, "removal-preview")
	if err != nil {
		return nil, err
	}
	return fetchJSON[RemovedProjectMemberResponse](ctx, p.t, &call{method: http.MethodGet, path: path})
}

func (p *ProjectsClient) UpdateMemberRole(ctx context.Context, projectID, userID string, role AssignableProjectRole) (*ProjectMemberRoleResponse, error) {
	if role == ProjectRoleOwner {
		return nil, validationError("owner role cannot be assigned via role update.")
	}
	path, err := pathOf("projects", projectID, "members", userID)
	if err != nil {
		return nil, err
	}
	body := acctFieldsBody("role", string(role))
	return fetchJSON[ProjectMemberRoleResponse](ctx, p.t, &call{method: http.MethodPatch, path: path, json: body})
}

func (p *ProjectsClient) RemoveMember(ctx context.Context, projectID, userID string, opts *RemoveMemberOptions) (*RemovedProjectMemberResponse, error) {
	path, err := pathOf("projects", projectID, "members", userID)
	if err != nil {
		return nil, err
	}
	cl := &call{method: http.MethodDelete, path: path, idem: true}
	if opts != nil && opts.RevokeCreated {
		cl.query = &queryParams{pairs: []string{"revokeCreated", "true"}}
	}
	return fetchJSON[RemovedProjectMemberResponse](ctx, p.t, cl)
}

func (p *ProjectsClient) RevokeInvite(ctx context.Context, projectID, inviteID string) (*DeletedResponse, error) {
	path, err := pathOf("projects", projectID, "invites", inviteID)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, p.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (p *ProjectsClient) ListAuditLogs(ctx context.Context, projectID string, opts *ListAuditLogsOptions) (*Page[AuditLogEntry], error) {
	path, err := pathOf("projects", projectID, "audit")
	if err != nil {
		return nil, err
	}
	c := &call{method: http.MethodGet, path: path}
	if opts != nil {
		var q queryParams
		q.addInt("limit", opts.Limit)
		q.add("cursor", opts.Cursor)
		q.add("action", opts.Action)
		q.add("actionPrefix", opts.ActionPrefix)
		c.query = &q
	}
	return fetchPage[AuditLogEntry](ctx, p.t, c, "items")
}
