package terrascale

import (
	"fmt"
	"log/slog"
	"net/http"
	"time"
)

type AppAuthClientInfo struct {
	ID                          string   `json:"id"`
	Name                        string   `json:"name"`
	Issuer                      string   `json:"issuer"`
	RedirectURIs                []string `json:"redirectUris"`
	Scopes                      []string `json:"scopes"`
	CreatedAt                   string   `json:"createdAt"`
	UpdatedAt                   string   `json:"updatedAt"`
	PreviousSecretExpiresAt     string   `json:"previousSecretExpiresAt,omitempty"`
	RefreshTokenLifetimeSeconds int      `json:"refreshTokenLifetimeSeconds"`
	RefreshTokenIdleSeconds     int      `json:"refreshTokenIdleSeconds"`
	BackchannelLogoutURI        string   `json:"backchannelLogoutUri,omitempty"`
}

type AppAuthClientCredentials struct {
	Client       AppAuthClientInfo `json:"client"`
	ClientSecret string            `json:"clientSecret"`
}

func (c AppAuthClientCredentials) Format(f fmt.State, _ rune) {
	formatRedacted(f, c, "ClientSecret")
}

func (c AppAuthClientCredentials) LogValue() slog.Value {
	return logRedacted(c, "ClientSecret")
}

type CreateAppAuthClientRequest struct {
	Name                        string   `json:"name"`
	RedirectURIs                []string `json:"redirectUris"`
	Scopes                      []string `json:"scopes,omitempty"`
	RefreshTokenLifetimeSeconds *int     `json:"refreshTokenLifetimeSeconds,omitempty"`
	RefreshTokenIdleSeconds     *int     `json:"refreshTokenIdleSeconds,omitempty"`
	BackchannelLogoutURI        *string  `json:"backchannelLogoutUri,omitempty"`
}

type UpdateAppAuthClientRequest struct {
	Name                        *string  `json:"name,omitempty"`
	RedirectURIs                []string `json:"redirectUris,omitempty"`
	Scopes                      []string `json:"scopes,omitempty"`
	RefreshTokenLifetimeSeconds *int     `json:"refreshTokenLifetimeSeconds,omitempty"`
	RefreshTokenIdleSeconds     *int     `json:"refreshTokenIdleSeconds,omitempty"`
	BackchannelLogoutURI        *string  `json:"backchannelLogoutUri,omitempty"`
}

type RotateAppAuthClientSecretRequest struct {
	GraceSeconds *int `json:"graceSeconds,omitempty"`
}

type DeletedAppAuthClient struct {
	ID string `json:"id"`
}

type AppUserRecord struct {
	ID             string `json:"id"`
	Email          string `json:"email"`
	EmailVerified  bool   `json:"emailVerified"`
	Disabled       bool   `json:"disabled"`
	CreatedAt      string `json:"createdAt"`
	DisabledAt     string `json:"disabledAt,omitempty"`
	LastSignInAt   string `json:"lastSignInAt,omitempty"`
	ActiveSessions int    `json:"activeSessions"`
}

type AppUserPage struct {
	Items      []AppUserRecord `json:"items"`
	NextCursor string          `json:"nextCursor,omitempty"`
}

func (p *AppUserPage) PageCursor() (string, bool) {
	return p.NextCursor, true
}

type AppUserSession struct {
	Sid       string `json:"sid"`
	Active    bool   `json:"active"`
	AuthTime  string `json:"authTime,omitempty"`
	ExpiresAt string `json:"expiresAt,omitempty"`
}

type AppAuthSigningKey struct {
	Kid       string `json:"kid"`
	Status    string `json:"status"`
	RetiresAt string `json:"retiresAt,omitempty"`
}

type RotateAppAuthSigningKeyRequest struct {
	RetirePrevious bool `json:"retirePrevious"`
}

type AppAuthSigningKeys struct {
	Items       []AppAuthSigningKey `json:"items"`
	RotatedAt   string              `json:"rotatedAt,omitempty"`
	RotatableAt string              `json:"rotatableAt"`
}

type AppUserSessionList struct {
	UserID string           `json:"userId"`
	Items  []AppUserSession `json:"items"`
}

type AppAuthIssuerOptions struct {
	Issuer       string
	ClientID     string
	ClientSecret string
	HTTPClient   *http.Client
	Timeout      time.Duration
}

func (o AppAuthIssuerOptions) Format(f fmt.State, _ rune) {
	formatRedacted(f, o, "ClientSecret")
}

func (o AppAuthIssuerOptions) LogValue() slog.Value {
	return logRedacted(o, "ClientSecret")
}

type AppAuthAuthorizationOptions struct {
	Scope     string
	Prompt    string
	MaxAge    *int
	UILocales string
}

type AppAuthAuthorization struct {
	URL          string
	State        string
	Nonce        string
	CodeVerifier string
}

func (a AppAuthAuthorization) Format(f fmt.State, _ rune) {
	formatRedacted(f, a, "CodeVerifier")
}

func (a AppAuthAuthorization) LogValue() slog.Value {
	return logRedacted(a, "CodeVerifier")
}

type AppAuthDiscovery struct {
	Issuer                           string   `json:"issuer"`
	AuthorizationEndpoint            string   `json:"authorization_endpoint"`
	TokenEndpoint                    string   `json:"token_endpoint"`
	UserInfoEndpoint                 string   `json:"userinfo_endpoint"`
	JwksURI                          string   `json:"jwks_uri"`
	RevocationEndpoint               string   `json:"revocation_endpoint"`
	IntrospectionEndpoint            string   `json:"introspection_endpoint"`
	ScopesSupported                  []string `json:"scopes_supported"`
	IDTokenSigningAlgValuesSupported []string `json:"id_token_signing_alg_values_supported"`
	PromptValuesSupported            []string `json:"prompt_values_supported"`
}

type AppAuthTokens struct {
	AccessToken           string `json:"access_token"`
	TokenType             string `json:"token_type"`
	ExpiresIn             int64  `json:"expires_in"`
	IDToken               string `json:"id_token"`
	Scope                 string `json:"scope"`
	RefreshToken          string `json:"refresh_token,omitempty"`
	RefreshTokenExpiresIn *int64 `json:"refresh_token_expires_in,omitempty"`
}

func (t AppAuthTokens) Format(f fmt.State, _ rune) {
	formatRedacted(f, t, "AccessToken", "IDToken", "RefreshToken")
}

func (t AppAuthTokens) LogValue() slog.Value {
	return logRedacted(t, "AccessToken", "IDToken", "RefreshToken")
}

type AppAuthUserInfo struct {
	Sub           string `json:"sub"`
	Email         string `json:"email,omitempty"`
	EmailVerified *bool  `json:"email_verified,omitempty"`
}

type AppAuthIntrospection struct {
	Active   bool   `json:"active"`
	Sub      string `json:"sub,omitempty"`
	ClientID string `json:"client_id,omitempty"`
	Scope    string `json:"scope,omitempty"`
	Exp      *int64 `json:"exp,omitempty"`
	Iat      *int64 `json:"iat,omitempty"`
	AuthTime *int64 `json:"auth_time,omitempty"`
	Sid      string `json:"sid,omitempty"`
}

type appAuthProtocolError struct {
	Error       string `json:"error"`
	Description string `json:"error_description"`
}
