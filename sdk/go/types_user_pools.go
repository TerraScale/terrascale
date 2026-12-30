package terrascale

import (
	"encoding/json"
	"fmt"
	"time"
)

type UserPoolPasskeySettings struct {
	RPID    string   `json:"rpId"`
	RPName  string   `json:"rpName"`
	Origins []string `json:"origins"`
}

type UserPoolSettings struct {
	DisplayName          string                   `json:"displayName,omitempty"`
	SignUpEnabled        bool                     `json:"signUpEnabled"`
	RequireVerifiedEmail bool                     `json:"requireVerifiedEmail"`
	EmailSignInEnabled   bool                     `json:"emailSignInEnabled"`
	MinPasswordLength    int                      `json:"minPasswordLength"`
	AccessTokenSeconds   int                      `json:"accessTokenSeconds"`
	SessionIdleSeconds   int                      `json:"sessionIdleSeconds"`
	SessionMaxSeconds    int                      `json:"sessionMaxSeconds"`
	MaxSessionsPerUser   int                      `json:"maxSessionsPerUser"`
	Passkeys             *UserPoolPasskeySettings `json:"passkeys,omitempty"`
	RedirectURIs         []string                 `json:"redirectUris"`
}

type UserPoolProvider struct {
	ClientID     string `json:"clientId"`
	ClientSecret string `json:"clientSecret"`
}

type SaveUserPoolOptions struct {
	Regions              []string                     `json:"-"`
	DisplayName          *string                      `json:"displayName,omitempty"`
	SignUpEnabled        *bool                        `json:"signUpEnabled,omitempty"`
	RequireVerifiedEmail *bool                        `json:"requireVerifiedEmail,omitempty"`
	EmailSignInEnabled   *bool                        `json:"emailSignInEnabled,omitempty"`
	MinPasswordLength    *int                         `json:"minPasswordLength,omitempty"`
	AccessTokenSeconds   *int                         `json:"accessTokenSeconds,omitempty"`
	SessionIdleSeconds   *int                         `json:"sessionIdleSeconds,omitempty"`
	SessionMaxSeconds    *int                         `json:"sessionMaxSeconds,omitempty"`
	MaxSessionsPerUser   *int                         `json:"maxSessionsPerUser,omitempty"`
	Passkeys             *UserPoolPasskeySettings     `json:"passkeys,omitempty"`
	RedirectURIs         []string                     `json:"redirectUris,omitempty"`
	Providers            map[string]*UserPoolProvider `json:"providers,omitempty"`
}

type UserPoolInfo struct {
	Name      string            `json:"name"`
	ProjectID string            `json:"projectId"`
	Issuer    string            `json:"issuer"`
	Regions   []string          `json:"regions"`
	CreatedAt time.Time         `json:"createdAt"`
	Settings  *UserPoolSettings `json:"settings,omitempty"`
	Providers map[string]string `json:"providers,omitempty"`
}

type PoolClientInfo struct {
	IP        string `json:"ip,omitempty"`
	UserAgent string `json:"userAgent,omitempty"`
}

type PoolUser struct {
	ID                string          `json:"id"`
	Email             string          `json:"email,omitempty"`
	EmailVerified     bool            `json:"emailVerified"`
	Username          string          `json:"username,omitempty"`
	Name              string          `json:"name,omitempty"`
	Metadata          json.RawMessage `json:"metadata,omitempty"`
	Disabled          bool            `json:"disabled"`
	HasPassword       bool            `json:"hasPassword"`
	MFAEnabled        bool            `json:"mfaEnabled"`
	CreatedAt         time.Time       `json:"createdAt"`
	UpdatedAt         time.Time       `json:"updatedAt"`
	DisabledAt        *time.Time      `json:"disabledAt,omitempty"`
	LastSignInAt      *time.Time      `json:"lastSignInAt,omitempty"`
	PendingEmail      string          `json:"pendingEmail,omitempty"`
	RecoveryCodesLeft *int            `json:"recoveryCodesLeft,omitempty"`
}

type PoolUserPage struct {
	Items      []PoolUser `json:"items"`
	NextCursor string     `json:"nextCursor,omitempty"`
}

type PoolUserListOptions struct {
	Limit    int
	Cursor   string
	TenantID string
}

type CreatePoolUser struct {
	ID            string `json:"id,omitempty"`
	Email         string `json:"email,omitempty"`
	EmailVerified bool   `json:"emailVerified,omitempty"`
	Username      string `json:"username,omitempty"`
	Name          string `json:"name,omitempty"`
	Password      string `json:"password,omitempty"`
	Metadata      any    `json:"metadata,omitempty"`
}

type UpdatePoolUser struct {
	Email         *string `json:"email,omitempty"`
	EmailVerified *bool   `json:"emailVerified,omitempty"`
	Username      *string `json:"username,omitempty"`
	Name          *string `json:"name,omitempty"`
	Password      *string `json:"password,omitempty"`
	Metadata      any     `json:"metadata,omitempty"`
}

type PoolSession struct {
	ID              string          `json:"id"`
	UserID          string          `json:"userId"`
	AuthenticatedAt time.Time       `json:"authenticatedAt"`
	LastUsedAt      time.Time       `json:"lastUsedAt"`
	ExpiresAt       time.Time       `json:"expiresAt"`
	Methods         []string        `json:"methods"`
	Client          *PoolClientInfo `json:"client,omitempty"`
}

type PoolSessionTokens struct {
	SessionID             string    `json:"sessionId"`
	AccessToken           string    `json:"accessToken"`
	AccessTokenExpiresAt  time.Time `json:"accessTokenExpiresAt"`
	RefreshToken          string    `json:"refreshToken"`
	RefreshTokenExpiresAt time.Time `json:"refreshTokenExpiresAt"`
}

type PoolMFAChallenge struct {
	Token     string    `json:"token"`
	ExpiresAt time.Time `json:"expiresAt"`
	Methods   []string  `json:"methods"`
}

type PoolSignInStatus string

const (
	PoolSignedIn    PoolSignInStatus = "signed_in"
	PoolMFARequired PoolSignInStatus = "mfa_required"
)

type PoolSignInResult struct {
	Status    PoolSignInStatus   `json:"status"`
	User      *PoolUser          `json:"user,omitempty"`
	Session   *PoolSessionTokens `json:"session,omitempty"`
	Challenge *PoolMFAChallenge  `json:"challenge,omitempty"`
	Created   bool               `json:"created"`
}

type PoolDelivery struct {
	To        string    `json:"to"`
	UserID    string    `json:"userId"`
	Token     string    `json:"token"`
	ExpiresAt time.Time `json:"expiresAt"`
}

type PoolSignUp struct {
	Email    string          `json:"email,omitempty"`
	Username string          `json:"username,omitempty"`
	Password string          `json:"password"`
	Name     string          `json:"name,omitempty"`
	Metadata any             `json:"metadata,omitempty"`
	Client   *PoolClientInfo `json:"client,omitempty"`
}

type PoolSignUpResult struct {
	User         PoolUser           `json:"user"`
	Verification *PoolDelivery      `json:"verification,omitempty"`
	Session      *PoolSessionTokens `json:"session,omitempty"`
}

type PoolSignIn struct {
	Identifier string          `json:"identifier"`
	Password   string          `json:"password"`
	Client     *PoolClientInfo `json:"client,omitempty"`
}

type PoolMFASignIn struct {
	ChallengeToken string          `json:"challengeToken"`
	Code           string          `json:"code"`
	Client         *PoolClientInfo `json:"client,omitempty"`
}

type PoolVerifiedSession struct {
	User    PoolUser    `json:"user"`
	Session PoolSession `json:"session"`
}

type PoolPasswordChange struct {
	AccessToken     string `json:"accessToken"`
	CurrentPassword string `json:"currentPassword,omitempty"`
	NewPassword     string `json:"newPassword"`
}

type PoolPasswordReset struct {
	Token       string          `json:"token"`
	NewPassword string          `json:"newPassword"`
	Client      *PoolClientInfo `json:"client,omitempty"`
}

type PoolEmailVerification struct {
	Token       string `json:"token"`
	AccessToken string `json:"accessToken,omitempty"`
	Password    string `json:"password,omitempty"`
}

type PoolTOTPSetup struct {
	Secret string `json:"secret"`
	URI    string `json:"uri"`
}

type PoolPasskey struct {
	ID         string     `json:"id"`
	Name       string     `json:"name"`
	CreatedAt  time.Time  `json:"createdAt"`
	LastUsedAt *time.Time `json:"lastUsedAt,omitempty"`
	RPID       string     `json:"rpId,omitempty"`
}

type PoolPasskeyCeremony struct {
	ChallengeToken string          `json:"challengeToken"`
	PublicKey      json.RawMessage `json:"publicKey"`
	ExpiresAt      time.Time       `json:"expiresAt"`
}

type PoolPasskeyRegistration struct {
	AccessToken       string `json:"accessToken"`
	ChallengeToken    string `json:"challengeToken"`
	CredentialID      string `json:"credentialId"`
	ClientDataJSON    string `json:"clientDataJson"`
	AttestationObject string `json:"attestationObject"`
	Name              string `json:"name,omitempty"`
}

type PoolPasskeyAssertion struct {
	ChallengeToken    string          `json:"challengeToken"`
	CredentialID      string          `json:"credentialId"`
	ClientDataJSON    string          `json:"clientDataJson"`
	AuthenticatorData string          `json:"authenticatorData"`
	Signature         string          `json:"signature"`
	Client            *PoolClientInfo `json:"client,omitempty"`
}

type PoolEmailSignIn struct {
	Identifier string          `json:"identifier"`
	SignUp     bool            `json:"signUp,omitempty"`
	Client     *PoolClientInfo `json:"client,omitempty"`
}

type PoolEmailSignInDelivery struct {
	To        string    `json:"to"`
	UserID    string    `json:"userId,omitempty"`
	Token     string    `json:"token"`
	Code      string    `json:"code"`
	ExpiresAt time.Time `json:"expiresAt"`
}

type PoolEmailSignInStart struct {
	ChallengeToken string                   `json:"challengeToken"`
	ExpiresAt      time.Time                `json:"expiresAt"`
	Delivery       *PoolEmailSignInDelivery `json:"delivery,omitempty"`
}

type PoolEmailSignInFinish struct {
	Token          string          `json:"token,omitempty"`
	ChallengeToken string          `json:"challengeToken,omitempty"`
	Code           string          `json:"code,omitempty"`
	Client         *PoolClientInfo `json:"client,omitempty"`
}

type PoolPasskeyDomainPage struct {
	Items      []UserPoolPasskeySettings `json:"items"`
	NextCursor string                    `json:"nextCursor,omitempty"`
}

type PoolAccountExport struct {
	User             PoolUser             `json:"user"`
	Sessions         []PoolSession        `json:"sessions"`
	Passkeys         []PoolPasskey        `json:"passkeys"`
	Identities       []PoolImportIdentity `json:"identities"`
	Tenants          []PoolTenantLink     `json:"tenants"`
	Events           []PoolEvent          `json:"events"`
	NextEventsCursor string               `json:"nextEventsCursor,omitempty"`
}

type PoolSocialStart struct {
	AuthorizationURL string    `json:"authorizationUrl"`
	State            string    `json:"state"`
	ExpiresAt        time.Time `json:"expiresAt"`
}

type PoolSocialFinish struct {
	State  string          `json:"state"`
	Code   string          `json:"code"`
	Client *PoolClientInfo `json:"client,omitempty"`
}

type PoolTenantLink struct {
	TenantID string    `json:"tenantId"`
	Role     string    `json:"role,omitempty"`
	LinkedAt time.Time `json:"linkedAt"`
}

type PoolEvent struct {
	ID        string    `json:"id"`
	Type      string    `json:"type"`
	UserID    string    `json:"userId,omitempty"`
	SessionID string    `json:"sessionId,omitempty"`
	IP        string    `json:"ip,omitempty"`
	Detail    string    `json:"detail,omitempty"`
	At        time.Time `json:"at"`
}

type PoolEventPage struct {
	Items      []PoolEvent `json:"items"`
	NextCursor string      `json:"nextCursor,omitempty"`
}

type PoolEventOptions struct {
	UserID string
	Limit  int
	Cursor string
}

type PoolRevocation struct {
	Sequence  int64     `json:"sequence"`
	SessionID string    `json:"sessionId"`
	UserID    string    `json:"userId"`
	Reason    string    `json:"reason"`
	RevokedAt time.Time `json:"revokedAt"`
}

type PoolRevocationPage struct {
	Items  []PoolRevocation `json:"items"`
	Cursor int64            `json:"cursor"`
	Reset  bool             `json:"reset"`
}

type PoolPublicKey struct {
	KeyID string `json:"kid"`
	Curve string `json:"crv"`
	X     string `json:"x"`
	Y     string `json:"y"`
}

type PoolImportPasskey struct {
	CredentialID  string     `json:"credentialId"`
	PublicKeyCOSE string     `json:"publicKeyCose"`
	SignCount     int64      `json:"signCount,omitempty"`
	Name          string     `json:"name,omitempty"`
	CreatedAt     *time.Time `json:"createdAt,omitempty"`
	RPID          string     `json:"rpId,omitempty"`
}

type PoolImportIdentity struct {
	Provider string `json:"provider"`
	Subject  string `json:"subject"`
}

type PoolImportUser struct {
	ID                 string               `json:"id,omitempty"`
	Email              string               `json:"email,omitempty"`
	EmailVerified      bool                 `json:"emailVerified,omitempty"`
	Username           string               `json:"username,omitempty"`
	Name               string               `json:"name,omitempty"`
	Metadata           json.RawMessage      `json:"metadata,omitempty"`
	PasswordHash       string               `json:"passwordHash,omitempty"`
	Disabled           bool                 `json:"disabled,omitempty"`
	TOTPSecret         string               `json:"totpSecret,omitempty"`
	RecoveryCodeHashes []string             `json:"recoveryCodeHashes,omitempty"`
	Passkeys           []PoolImportPasskey  `json:"passkeys,omitempty"`
	Identities         []PoolImportIdentity `json:"identities,omitempty"`
	CreatedAt          *time.Time           `json:"createdAt,omitempty"`
}

type PoolImportOptions struct {
	UpdateExisting    bool
	ReplaceUnverified bool
}

type PoolImportRow struct {
	Index   int    `json:"index"`
	Status  string `json:"status"`
	ID      string `json:"id,omitempty"`
	Code    string `json:"code,omitempty"`
	Message string `json:"message,omitempty"`
}

type PoolImportResult struct {
	Created   int             `json:"created"`
	Updated   int             `json:"updated"`
	Unchanged int             `json:"unchanged"`
	Failed    int             `json:"failed"`
	Rows      []PoolImportRow `json:"rows"`
}

type PoolExportOptions struct {
	Limit          int
	Cursor         string
	IncludeSecrets bool
}

type PoolExportPage struct {
	Users      []PoolImportUser `json:"users"`
	NextCursor string           `json:"nextCursor,omitempty"`
}

func (v UserPoolProvider) Format(f fmt.State, _ rune) { formatRedacted(f, v, "ClientSecret") }

func (v CreatePoolUser) Format(f fmt.State, _ rune) { formatRedacted(f, v, "Password") }

func (v UpdatePoolUser) Format(f fmt.State, _ rune) { formatRedacted(f, v, "Password") }

func (v PoolSessionTokens) Format(f fmt.State, _ rune) {
	formatRedacted(f, v, "AccessToken", "RefreshToken")
}

func (v PoolMFAChallenge) Format(f fmt.State, _ rune) { formatRedacted(f, v, "Token") }

func (v PoolDelivery) Format(f fmt.State, _ rune) { formatRedacted(f, v, "Token") }

func (v PoolSignUp) Format(f fmt.State, _ rune) { formatRedacted(f, v, "Password") }

func (v PoolSignIn) Format(f fmt.State, _ rune) { formatRedacted(f, v, "Password") }

func (v PoolMFASignIn) Format(f fmt.State, _ rune) { formatRedacted(f, v, "ChallengeToken", "Code") }

func (v PoolPasswordChange) Format(f fmt.State, _ rune) {
	formatRedacted(f, v, "AccessToken", "CurrentPassword", "NewPassword")
}

func (v PoolPasswordReset) Format(f fmt.State, _ rune) { formatRedacted(f, v, "Token", "NewPassword") }

func (v PoolEmailVerification) Format(f fmt.State, _ rune) {
	formatRedacted(f, v, "Token", "AccessToken", "Password")
}

func (v PoolTOTPSetup) Format(f fmt.State, _ rune) { formatRedacted(f, v, "Secret", "URI") }

func (v PoolPasskeyCeremony) Format(f fmt.State, _ rune) {
	formatRedacted(f, v, "ChallengeToken", "PublicKey")
}

func (v PoolPasskeyRegistration) Format(f fmt.State, _ rune) {
	formatRedacted(f, v, "AccessToken", "ChallengeToken")
}

func (v PoolPasskeyAssertion) Format(f fmt.State, _ rune) {
	formatRedacted(f, v, "ChallengeToken", "Signature")
}

func (v PoolEmailSignInDelivery) Format(f fmt.State, _ rune) { formatRedacted(f, v, "Token", "Code") }

func (v PoolEmailSignInStart) Format(f fmt.State, _ rune) { formatRedacted(f, v, "ChallengeToken") }

func (v PoolEmailSignInFinish) Format(f fmt.State, _ rune) {
	formatRedacted(f, v, "Token", "ChallengeToken", "Code")
}

func (v PoolSocialStart) Format(f fmt.State, _ rune) {
	formatRedacted(f, v, "AuthorizationURL", "State")
}

func (v PoolSocialFinish) Format(f fmt.State, _ rune) { formatRedacted(f, v, "State", "Code") }

func (v PoolImportUser) Format(f fmt.State, _ rune) {
	formatRedacted(f, v, "PasswordHash", "TOTPSecret", "RecoveryCodeHashes")
}
