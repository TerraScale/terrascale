package terrascale

import (
	"context"
	"net/http"
	"time"
)

type PreviousOwnerRole string

const (
	PreviousOwnerLeave  PreviousOwnerRole = "leave"
	PreviousOwnerAdmin  PreviousOwnerRole = "admin"
	PreviousOwnerMember PreviousOwnerRole = "member"
	PreviousOwnerViewer PreviousOwnerRole = "viewer"
)

type InheritedAccessDecision string

const (
	InheritedAccessKeep        InheritedAccessDecision = "keep"
	InheritedAccessRevoke      InheritedAccessDecision = "revoke"
	InheritedAccessRevokeLater InheritedAccessDecision = "revoke_later"
)

type ProjectTransferInfo struct {
	ID                string            `json:"id"`
	ProjectID         string            `json:"projectId"`
	ProjectName       string            `json:"projectName"`
	Kind              string            `json:"kind"`
	State             string            `json:"state"`
	Direction         string            `json:"direction"`
	FromName          string            `json:"fromName"`
	ToEmail           string            `json:"toEmail"`
	PreviousOwnerRole PreviousOwnerRole `json:"previousOwnerRole"`
	Note              string            `json:"note,omitempty"`
	Personal          bool              `json:"personal"`
	CreatedAt         string            `json:"createdAt"`
	ExpiresAt         string            `json:"expiresAt"`
	AcceptedAt        string            `json:"acceptedAt,omitempty"`
	SwitchAt          string            `json:"switchAt,omitempty"`
	SwitchedAt        string            `json:"switchedAt,omitempty"`
	EndedAt           string            `json:"endedAt,omitempty"`
	HoldHours         int               `json:"holdHours"`
	Reschedules       int               `json:"reschedules"`
	RescheduleReason  string            `json:"rescheduleReason,omitempty"`
	NewName           string            `json:"newName,omitempty"`
	FenceStart        string            `json:"fenceStart,omitempty"`
	LaggingRegions    []string          `json:"laggingRegions"`
	CaughtUpAt        string            `json:"caughtUpAt,omitempty"`
}

type ProjectTransferList struct {
	Incoming []ProjectTransferInfo `json:"incoming"`
	Outgoing []ProjectTransferInfo `json:"outgoing"`
}

type TransferBlocker struct {
	Code     string `json:"code"`
	Message  string `json:"message"`
	Resource string `json:"resource,omitempty"`
	Limit    *int64 `json:"limit,omitempty"`
	Used     *int64 `json:"used,omitempty"`
	After    *int64 `json:"after,omitempty"`
}

type TransferWarning struct {
	Code    string `json:"code"`
	Message string `json:"message"`
}

type TransferLimitRow struct {
	Resource string `json:"resource"`
	Label    string `json:"label"`
	Now      int64  `json:"now"`
	After    int64  `json:"after"`
	Limit    *int64 `json:"limit,omitempty"`
}

type TransferFitReport struct {
	Fits                          bool               `json:"fits"`
	PlanSlug                      string             `json:"planSlug"`
	PlanName                      string             `json:"planName"`
	MonthlyPriceCents             int64              `json:"monthlyPriceCents"`
	Currency                      string             `json:"currency"`
	Limits                        []TransferLimitRow `json:"limits"`
	Blockers                      []TransferBlocker  `json:"blockers"`
	Warnings                      []TransferWarning  `json:"warnings"`
	ProjectOperationsLast30Days   int64              `json:"projectOperationsLast30Days"`
	ExpectedOperationsRestOfMonth int64              `json:"expectedOperationsRestOfMonth"`
	EndsPlanOverride              bool               `json:"endsPlanOverride"`
	PlanOverrideSlug              string             `json:"planOverrideSlug,omitempty"`
}

type TransferContents struct {
	Databases                int   `json:"databases"`
	Tenants                  int   `json:"tenants"`
	Buckets                  int   `json:"buckets"`
	Apps                     int   `json:"apps"`
	CustomDomains            int   `json:"customDomains"`
	Members                  int   `json:"members"`
	PendingInvites           int   `json:"pendingInvites"`
	PendingInvitesFromSender int   `json:"pendingInvitesFromSender"`
	ApiKeys                  int   `json:"apiKeys"`
	ApiKeysFromSender        int   `json:"apiKeysFromSender"`
	Webhooks                 int   `json:"webhooks"`
	WebhookHosts             int   `json:"webhookHosts"`
	OAuthClients             int   `json:"oAuthClients"`
	SignInClients            int   `json:"signInClients"`
	StorageBytes             int64 `json:"storageBytes"`
	UsesContainers           bool  `json:"usesContainers"`
	UsesRegistry             bool  `json:"usesRegistry"`
}

type TransferDetails struct {
	Members []ProjectMemberInfo `json:"members"`
	Invites []ProjectInviteInfo `json:"invites"`
	Keys    []ApiKeyInfo        `json:"keys"`
}

type ProjectTransferReview struct {
	Transfer      ProjectTransferInfo `json:"transfer"`
	Contents      TransferContents    `json:"contents"`
	Fit           TransferFitReport   `json:"fit"`
	NameTaken     bool                `json:"nameTaken"`
	SuggestedName string              `json:"suggestedName,omitempty"`
	HoldHours     int                 `json:"holdHours"`
	Details       *TransferDetails    `json:"details,omitempty"`
}

type ProjectTransferEnded struct {
	Cancelled  bool   `json:"cancelled"`
	TransferID string `json:"transferId"`
	State      string `json:"state"`
}

type TransferBlockState struct {
	Blocked bool `json:"blocked"`
}

type StartProjectTransferRequest struct {
	ProjectID         string            `json:"projectId"`
	ToEmail           string            `json:"toEmail"`
	ConfirmName       string            `json:"confirmName"`
	PreviousOwnerRole PreviousOwnerRole `json:"previousOwnerRole,omitempty"`
	Note              string            `json:"note,omitempty"`
	Password          string            `json:"password,omitempty"`
	Code              string            `json:"code,omitempty"`
}

type AcceptProjectTransferRequest struct {
	ConfirmName       string            `json:"confirmName"`
	PreviousOwnerRole PreviousOwnerRole `json:"previousOwnerRole,omitempty"`
	NewName           string            `json:"newName,omitempty"`
	Password          string            `json:"password,omitempty"`
	Code              string            `json:"code,omitempty"`
}

type InheritedAccessItem struct {
	Kind              string                  `json:"kind"`
	ID                string                  `json:"id"`
	Name              string                  `json:"name"`
	Detail            string                  `json:"detail,omitempty"`
	CreatedAt         string                  `json:"createdAt,omitempty"`
	FromPreviousOwner bool                    `json:"fromPreviousOwner"`
	Decision          InheritedAccessDecision `json:"decision,omitempty"`
	RevokeAt          string                  `json:"revokeAt,omitempty"`
}

type InheritedAccessInfo struct {
	TransferID    string                `json:"transferId"`
	ProjectID     string                `json:"projectId"`
	PreviousOwner string                `json:"previousOwner"`
	SwitchedAt    string                `json:"switchedAt,omitempty"`
	Items         []InheritedAccessItem `json:"items"`
	AllReviewed   bool                  `json:"allReviewed"`
}

type ReviewInheritedAccessRequest struct {
	Kind     string                  `json:"kind"`
	ID       string                  `json:"id"`
	Decision InheritedAccessDecision `json:"decision"`
	RevokeAt *time.Time              `json:"revokeAt,omitempty"`
}

type ProjectTransfersClient struct {
	t *transport
}

func (p *ProjectsClient) Transfers() *ProjectTransfersClient {
	return &ProjectTransfersClient{t: p.t}
}

func (c *ProjectTransfersClient) Start(ctx context.Context, req StartProjectTransferRequest) (*ProjectTransferInfo, error) {
	return fetchJSON[ProjectTransferInfo](ctx, c.t, &call{method: http.MethodPost, path: "/ownership-transfers", json: req})
}

func (c *ProjectTransfersClient) List(ctx context.Context) (*ProjectTransferList, error) {
	return fetchJSON[ProjectTransferList](ctx, c.t, &call{method: http.MethodGet, path: "/ownership-transfers"})
}

func (c *ProjectTransfersClient) Get(ctx context.Context, transferID string) (*ProjectTransferInfo, error) {
	return c.transfer(ctx, http.MethodGet, transferID, "", nil)
}

func (c *ProjectTransfersClient) Review(ctx context.Context, transferID string) (*ProjectTransferReview, error) {
	path, err := pathOf("ownership-transfers", transferID, "review")
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProjectTransferReview](ctx, c.t, &call{method: http.MethodGet, path: path})
}

func (c *ProjectTransfersClient) Accept(ctx context.Context, transferID string, req AcceptProjectTransferRequest) (*ProjectTransferInfo, error) {
	return c.transfer(ctx, http.MethodPost, transferID, "accept", req)
}

func (c *ProjectTransfersClient) Decline(ctx context.Context, transferID string) (*ProjectTransferEnded, error) {
	return c.end(ctx, transferID, "decline")
}

func (c *ProjectTransfersClient) Cancel(ctx context.Context, transferID string) (*ProjectTransferEnded, error) {
	return c.end(ctx, transferID, "cancel")
}

func (c *ProjectTransfersClient) CancelByLink(ctx context.Context, token string) (*ProjectTransferEnded, error) {
	return fetchJSON[ProjectTransferEnded](ctx, c.t, &call{method: http.MethodPost, path: "/ownership-transfers/cancel-link", json: acctFieldsBody("token", token)})
}

func (c *ProjectTransfersClient) BlockByLink(ctx context.Context, token string) (*TransferBlockState, error) {
	return fetchJSON[TransferBlockState](ctx, c.t, &call{method: http.MethodPost, path: "/ownership-transfers/block-link", json: acctFieldsBody("token", token)})
}

func (c *ProjectTransfersClient) Unblock(ctx context.Context) (*TransferBlockState, error) {
	return fetchJSON[TransferBlockState](ctx, c.t, &call{method: http.MethodDelete, path: "/ownership-transfers/block", idem: true})
}

func (c *ProjectTransfersClient) ListInheritedAccess(ctx context.Context, transferID string) (*InheritedAccessInfo, error) {
	path, err := pathOf("ownership-transfers", transferID, "inherited-access")
	if err != nil {
		return nil, err
	}
	return fetchJSON[InheritedAccessInfo](ctx, c.t, &call{method: http.MethodGet, path: path})
}

func (c *ProjectTransfersClient) ReviewInheritedAccess(ctx context.Context, transferID string, req ReviewInheritedAccessRequest) (*InheritedAccessInfo, error) {
	path, err := pathOf("ownership-transfers", transferID, "inherited-access")
	if err != nil {
		return nil, err
	}
	return fetchJSON[InheritedAccessInfo](ctx, c.t, &call{method: http.MethodPost, path: path, json: req})
}

func (c *ProjectTransfersClient) transfer(ctx context.Context, method, transferID, action string, body any) (*ProjectTransferInfo, error) {
	segments := []string{"ownership-transfers", transferID}
	if action != "" {
		segments = append(segments, action)
	}
	path, err := pathOf(segments...)
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProjectTransferInfo](ctx, c.t, &call{method: method, path: path, json: body})
}

func (c *ProjectTransfersClient) end(ctx context.Context, transferID, action string) (*ProjectTransferEnded, error) {
	path, err := pathOf("ownership-transfers", transferID, action)
	if err != nil {
		return nil, err
	}
	return fetchJSON[ProjectTransferEnded](ctx, c.t, &call{method: http.MethodPost, path: path})
}
