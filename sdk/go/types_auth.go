package terrascale

import (
	"bytes"
	"encoding/json"
	"errors"
)

type RegisterRequest struct {
	Email    string `json:"email"`
	Password string `json:"password"`
	Name     string `json:"name"`
}

type LoginRequest struct {
	Email    string `json:"email"`
	Password string `json:"password"`
}

type UserInfo struct {
	ID            string `json:"id"`
	Email         string `json:"email"`
	Name          string `json:"name"`
	CreatedAt     string `json:"createdAt"`
	EmailVerified *bool  `json:"emailVerified,omitempty"`
}

type AuthResponse struct {
	Token string   `json:"token"`
	User  UserInfo `json:"user"`
}

type LogoutResponse struct {
	SignedOut bool `json:"signedOut"`
}

type MfaChallengeResponse struct {
	MfaRequired    bool   `json:"mfaRequired"`
	ChallengeToken string `json:"challengeToken"`
}

type LoginResponse struct {
	Auth      *AuthResponse
	Challenge *MfaChallengeResponse
}

func (r *LoginResponse) IsMfaChallenge() bool {
	return r != nil && r.Challenge != nil
}

func IsMfaChallenge(r *LoginResponse) bool {
	return r.IsMfaChallenge()
}

var (
	loginMfaTrue             = []byte("true")
	loginMfaFalse            = []byte("false")
	errLoginResponseType     = errors.New("login response must be a JSON object")
	errLoginMfaRequired      = errors.New("login response mfaRequired must be a boolean")
	errLoginMissingChallenge = errors.New("login response requires challengeToken when mfaRequired is true")
	errLoginMissingToken     = errors.New("login response requires token when mfaRequired is false")
)

type loginWire struct {
	Token          string          `json:"token"`
	User           UserInfo        `json:"user"`
	MfaRequired    json.RawMessage `json:"mfaRequired"`
	ChallengeToken string          `json:"challengeToken"`
}

func (r *LoginResponse) UnmarshalJSON(data []byte) error {
	if firstJSONByte(data) != '{' {
		return errLoginResponseType
	}
	var w loginWire
	if err := unmarshalExact(data, &w); err != nil {
		return err
	}
	mfaRequired := false
	if raw := bytes.TrimSpace(w.MfaRequired); len(raw) > 0 {
		switch {
		case bytes.Equal(raw, loginMfaTrue):
			mfaRequired = true
		case bytes.Equal(raw, loginMfaFalse):
			mfaRequired = false
		default:
			return errLoginMfaRequired
		}
	}
	if mfaRequired {
		if w.ChallengeToken == "" {
			return errLoginMissingChallenge
		}
		r.Auth = nil
		r.Challenge = &MfaChallengeResponse{MfaRequired: true, ChallengeToken: w.ChallengeToken}
		return nil
	}
	if w.Token == "" {
		return errLoginMissingToken
	}
	r.Challenge = nil
	r.Auth = &AuthResponse{Token: w.Token, User: w.User}
	return nil
}

func (r LoginResponse) MarshalJSON() ([]byte, error) {
	if r.Challenge != nil {
		b := make([]byte, 0, 48+len(r.Challenge.ChallengeToken))
		b = append(b, `{"mfaRequired":true,"challengeToken":`...)
		b = appendJSONString(b, r.Challenge.ChallengeToken)
		return append(b, '}'), nil
	}
	if r.Auth != nil {
		return json.Marshal(r.Auth)
	}
	return []byte("null"), nil
}

type MfaStatus struct {
	Enabled                bool   `json:"enabled"`
	RecoveryCodesRemaining int    `json:"recoveryCodesRemaining"`
	EnabledAt              string `json:"enabledAt,omitempty"`
}

type MfaSetup struct {
	Secret        string   `json:"secret"`
	OtpauthURI    string   `json:"otpauthUri"`
	RecoveryCodes []string `json:"recoveryCodes"`
}

type MfaConfirmation struct {
	Enabled                bool `json:"enabled"`
	RecoveryCodesRemaining int  `json:"recoveryCodesRemaining"`
}

type MfaDisabled struct {
	Enabled bool `json:"enabled"`
}

type MfaDisableInput struct {
	Password *string `json:"password"`
	Code     string  `json:"code"`
}

type MfaChallengeInput struct {
	ChallengeToken string `json:"challengeToken"`
	Code           string `json:"code"`
}

type ChangePasswordRequest struct {
	CurrentPassword string `json:"currentPassword"`
	NewPassword     string `json:"newPassword"`
}

type PasswordChangedResponse struct {
	Changed         bool `json:"changed"`
	RevokedSessions int  `json:"revokedSessions"`
}

type VerifyEmailRequest struct {
	Token string `json:"token"`
}

type EmailVerifiedResponse struct {
	Verified bool `json:"verified"`
}

type ResendVerificationResponse struct {
	Sent            bool `json:"sent"`
	AlreadyVerified bool `json:"alreadyVerified"`
}

type ForgotPasswordRequest struct {
	Email string `json:"email"`
}

type ForgotPasswordResponse struct {
	Accepted bool   `json:"accepted"`
	Message  string `json:"message"`
}

type ResetPasswordRequest struct {
	Token       string `json:"token"`
	NewPassword string `json:"newPassword"`
}

type PasswordResetResponse struct {
	Reset           bool `json:"reset"`
	RevokedSessions int  `json:"revokedSessions"`
}

type UpdateProfileRequest struct {
	Name string `json:"name"`
}

type SessionInfo struct {
	ID        string `json:"id"`
	CreatedAt string `json:"createdAt"`
	ExpiresAt string `json:"expiresAt"`
	Current   bool   `json:"current"`
	Browser   string `json:"browser,omitempty"`
	System    string `json:"system,omitempty"`
	Country   string `json:"country,omitempty"`
}

type SessionsRevokedResponse struct {
	Revoked int `json:"revoked"`
}

type AccountDeletedResponse struct {
	ID              string `json:"id"`
	DeletedProjects int    `json:"deletedProjects"`
	Deleted         bool   `json:"deleted"`
}

type SocialProvider string

const (
	SocialGoogle SocialProvider = "google"
	SocialGitHub SocialProvider = "github"
)

type AccountSummary struct {
	User               UserInfo         `json:"user"`
	MfaEnabled         bool             `json:"mfaEnabled"`
	LinkedProviders    []SocialProvider `json:"linkedProviders"`
	PlanSlug           string           `json:"planSlug"`
	PlanName           string           `json:"planName"`
	SubscriptionStatus string           `json:"subscriptionStatus"`
	CancelAtPeriodEnd  bool             `json:"cancelAtPeriodEnd"`
	CurrentPeriodEnd   string           `json:"currentPeriodEnd,omitempty"`
	OwnedProjects      int              `json:"ownedProjects"`
	SharedProjects     int              `json:"sharedProjects"`
}

type SocialIdentity struct {
	Provider  SocialProvider `json:"provider"`
	Email     string         `json:"email"`
	CreatedAt string         `json:"createdAt"`
}

type SocialIdentityList struct {
	Items              []SocialIdentity `json:"items"`
	AvailableProviders []SocialProvider `json:"availableProviders"`
}

type SocialIdentityUnlinked struct {
	Provider SocialProvider `json:"provider"`
	Unlinked bool           `json:"unlinked"`
}

type AccountStepUp struct {
	Password *string `json:"password,omitempty"`
	Code     *string `json:"code,omitempty"`
}

type AccountStepUpRequirements struct {
	PasswordRequired  bool   `json:"passwordRequired"`
	CodeRequired      bool   `json:"codeRequired"`
	SignInRequired    bool   `json:"signInRequired"`
	RecentSignInUntil string `json:"recentSignInUntil,omitempty"`
}

type AccountExportMembership struct {
	ProjectID   string      `json:"projectId"`
	ProjectName string      `json:"projectName"`
	Role        ProjectRole `json:"role"`
	JoinedAt    string      `json:"joinedAt"`
}

type AccountExportProfile struct {
	ID            string `json:"id"`
	Email         string `json:"email"`
	Name          string `json:"name"`
	CreatedAt     string `json:"createdAt"`
	EmailVerified bool   `json:"emailVerified"`
	MfaEnabled    bool   `json:"mfaEnabled"`
}

type AccountExportSession struct {
	ID        string `json:"id"`
	CreatedAt string `json:"createdAt"`
	ExpiresAt string `json:"expiresAt"`
	Browser   string `json:"browser,omitempty"`
	System    string `json:"system,omitempty"`
	Country   string `json:"country,omitempty"`
}

type AccountExportOAuthClient struct {
	ID           string   `json:"id"`
	ProjectID    string   `json:"projectId"`
	ClientID     string   `json:"clientId"`
	Name         string   `json:"name"`
	RedirectURIs []string `json:"redirectUris"`
	Scopes       string   `json:"scopes"`
	IsPublic     bool     `json:"isPublic"`
	CreatedAt    string   `json:"createdAt"`
}

type AccountExportApiKey struct {
	ID         string   `json:"id"`
	Name       string   `json:"name"`
	Prefix     string   `json:"prefix"`
	Scopes     []string `json:"scopes,omitempty"`
	CreatedAt  string   `json:"createdAt"`
	ExpiresAt  string   `json:"expiresAt,omitempty"`
	LastUsedAt string   `json:"lastUsedAt,omitempty"`
}

type AccountExportNamedResource struct {
	TenantID  string `json:"tenantId,omitempty"`
	ID        string `json:"id"`
	Name      string `json:"name"`
	CreatedAt string `json:"createdAt"`
}

type AccountExportWebhook struct {
	ID          string   `json:"id"`
	URL         string   `json:"url"`
	Events      []string `json:"events"`
	Enabled     bool     `json:"enabled"`
	Description string   `json:"description,omitempty"`
	CreatedAt   string   `json:"createdAt"`
	UpdatedAt   string   `json:"updatedAt"`
}

type AccountExportProject struct {
	ID        string                       `json:"id"`
	Name      string                       `json:"name"`
	CreatedAt string                       `json:"createdAt"`
	APIKeys   []AccountExportApiKey        `json:"apiKeys"`
	Databases []AccountExportNamedResource `json:"databases"`
	Buckets   []AccountExportNamedResource `json:"buckets"`
	Webhooks  []AccountExportWebhook       `json:"webhooks"`
}

type AccountExportSubscription struct {
	PlanSlug          string `json:"planSlug"`
	PlanName          string `json:"planName"`
	Status            string `json:"status"`
	CurrentPeriodEnd  string `json:"currentPeriodEnd,omitempty"`
	CancelAtPeriodEnd bool   `json:"cancelAtPeriodEnd"`
}

type AccountExport struct {
	ExportedAt   string                     `json:"exportedAt"`
	Account      AccountExportProfile       `json:"account"`
	Sessions     []AccountExportSession     `json:"sessions"`
	OAuthClients []AccountExportOAuthClient `json:"oauthClients"`
	Projects     []AccountExportProject     `json:"projects"`
	Subscription *AccountExportSubscription `json:"subscription,omitempty"`
	Usage        *AccountUsage              `json:"usage,omitempty"`
	Memberships  []AccountExportMembership  `json:"memberships,omitempty"`
}

type CreateOAuthClientRequest struct {
	Name         string   `json:"name"`
	RedirectURIs []string `json:"redirectUris"`
	Scopes       *string  `json:"scopes,omitempty"`
	IsPublic     *bool    `json:"isPublic,omitempty"`
}

type UpdateOAuthClientRequest struct {
	Name         *string  `json:"name,omitempty"`
	RedirectURIs []string `json:"redirectUris,omitempty"`
}

type OAuthClientInfo struct {
	ID           string   `json:"id"`
	ProjectID    string   `json:"projectId"`
	ClientID     string   `json:"clientId"`
	Name         string   `json:"name"`
	RedirectURIs []string `json:"redirectUris"`
	Scopes       string   `json:"scopes"`
	IsPublic     bool     `json:"isPublic"`
	CreatedAt    string   `json:"createdAt"`
}

type CreatedOAuthClientResponse struct {
	Client       OAuthClientInfo `json:"client"`
	ClientSecret string          `json:"clientSecret,omitempty"`
}

type ExchangeCodeRequest struct {
	ClientID     string
	ClientSecret string
	Code         string
	RedirectURI  string
	CodeVerifier string
}

type RefreshTokenRequest struct {
	ClientID     string
	ClientSecret string
	RefreshToken string
	Scope        string
}

type OAuthTokenTypeHint string

const (
	TokenHintAccessToken  OAuthTokenTypeHint = "access_token"
	TokenHintRefreshToken OAuthTokenTypeHint = "refresh_token"
)

type RevokeTokenRequest struct {
	ClientID      string
	ClientSecret  string
	Token         string
	TokenTypeHint OAuthTokenTypeHint
}

type OAuthTokenResponse struct {
	AccessToken  string `json:"access_token"`
	TokenType    string `json:"token_type"`
	ExpiresIn    int64  `json:"expires_in"`
	RefreshToken string `json:"refresh_token,omitempty"`
	IDToken      string `json:"id_token,omitempty"`
	Scope        string `json:"scope"`
}

type OidcUserInfo struct {
	Sub           string `json:"sub"`
	Email         string `json:"email,omitempty"`
	EmailVerified *bool  `json:"email_verified,omitempty"`
	Name          string `json:"name,omitempty"`
}

type OAuthRevokeResponse struct {
	Revoked bool `json:"revoked"`
}
