package terrascale

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"time"
)

const AppAuthDefaultScope = "openid profile email"

type AppAuthIssuerClient struct {
	http         *http.Client
	issuer       string
	clientID     string
	clientSecret string
	basicAuth    string
}

func (c *AppAuthIssuerClient) Format(f fmt.State, _ rune) {
	formatHandle(f, "AppAuthIssuerClient", c)
}

func (c *AppAuthIssuerClient) LogValue() slog.Value {
	return slog.StringValue(handleText("AppAuthIssuerClient", c))
}

func NewAppAuthIssuerClient(opts AppAuthIssuerOptions) (*AppAuthIssuerClient, error) {
	raw := strings.TrimSpace(opts.Issuer)
	if raw == "" {
		return nil, validationError("AppAuthIssuerOptions.Issuer must not be empty.")
	}
	parsed, err := url.Parse(raw)
	if err != nil || (parsed.Scheme != "http" && parsed.Scheme != "https") || parsed.Host == "" || parsed.RawQuery != "" || parsed.Fragment != "" {
		return nil, validationError("Use the absolute issuer URL from the client registration.")
	}
	if opts.ClientID == "" {
		return nil, validationError("AppAuthIssuerOptions.ClientID must not be empty.")
	}
	if opts.ClientSecret == "" {
		return nil, validationError("AppAuthIssuerOptions.ClientSecret must not be empty.")
	}
	client := opts.HTTPClient
	if client == nil {
		timeout := opts.Timeout
		if timeout <= 0 {
			timeout = DefaultTimeout
		}
		client = &http.Client{Timeout: timeout}
	}
	creds := url.QueryEscape(opts.ClientID) + ":" + url.QueryEscape(opts.ClientSecret)
	return &AppAuthIssuerClient{
		http:         client,
		issuer:       trimTrailingSlashes(raw),
		clientID:     opts.ClientID,
		clientSecret: opts.ClientSecret,
		basicAuth:    "Basic " + base64.StdEncoding.EncodeToString([]byte(creds)),
	}, nil
}

func (c *AppAuthIssuerClient) Issuer() string {
	return c.issuer
}

func (c *AppAuthIssuerClient) ClientID() string {
	return c.clientID
}

func randomBase64URL(n int) (string, error) {
	buf := make([]byte, n)
	if _, err := rand.Read(buf); err != nil {
		return "", err
	}
	return base64.RawURLEncoding.EncodeToString(buf), nil
}

func escapeQueryComponent(v string) string {
	return strings.ReplaceAll(url.QueryEscape(v), "+", "%20")
}

func (c *AppAuthIssuerClient) CreateAuthorization(redirectURI string, opts *AppAuthAuthorizationOptions) (*AppAuthAuthorization, error) {
	if redirectURI == "" {
		return nil, validationError("redirectURI must not be empty.")
	}
	if _, err := url.Parse(redirectURI); err != nil {
		return nil, validationError("redirectURI must be a valid URL.")
	}
	scope := AppAuthDefaultScope
	var prompt, uiLocales string
	var maxAge *int
	if opts != nil {
		if opts.Scope != "" {
			scope = opts.Scope
		}
		if opts.MaxAge != nil && *opts.MaxAge < 0 {
			return nil, validationError("maxAge must not be negative.")
		}
		prompt = opts.Prompt
		maxAge = opts.MaxAge
		uiLocales = opts.UILocales
	}
	verifier, err := randomBase64URL(48)
	if err != nil {
		return nil, NewSdkError(KindInvalid, CodeCryptoUnavailable, "Failed to generate PKCE verifier.", 0, err)
	}
	state, err := randomBase64URL(24)
	if err != nil {
		return nil, NewSdkError(KindInvalid, CodeCryptoUnavailable, "Failed to generate state.", 0, err)
	}
	nonce, err := randomBase64URL(24)
	if err != nil {
		return nil, NewSdkError(KindInvalid, CodeCryptoUnavailable, "Failed to generate nonce.", 0, err)
	}
	sum := sha256.Sum256([]byte(verifier))
	challenge := base64.RawURLEncoding.EncodeToString(sum[:])
	pairs := [][2]string{
		{"client_id", c.clientID},
		{"redirect_uri", redirectURI},
		{"response_type", "code"},
		{"response_mode", "query"},
		{"scope", scope},
		{"state", state},
		{"nonce", nonce},
		{"code_challenge", challenge},
		{"code_challenge_method", "S256"},
	}
	if prompt != "" {
		pairs = append(pairs, [2]string{"prompt", prompt})
	}
	if maxAge != nil {
		pairs = append(pairs, [2]string{"max_age", strconv.Itoa(*maxAge)})
	}
	if uiLocales != "" {
		pairs = append(pairs, [2]string{"ui_locales", uiLocales})
	}
	var b strings.Builder
	b.WriteString(c.issuer)
	b.WriteString("/authorize?")
	for i, p := range pairs {
		if i > 0 {
			b.WriteByte('&')
		}
		b.WriteString(p[0])
		b.WriteByte('=')
		b.WriteString(escapeQueryComponent(p[1]))
	}
	return &AppAuthAuthorization{
		URL:          b.String(),
		State:        state,
		Nonce:        nonce,
		CodeVerifier: verifier,
	}, nil
}

func (c *AppAuthIssuerClient) Discover(ctx context.Context) (*AppAuthDiscovery, error) {
	req, err := c.newRequest(ctx, http.MethodGet, "/.well-known/openid-configuration", nil, "")
	if err != nil {
		return nil, err
	}
	out := new(AppAuthDiscovery)
	if err := c.do(ctx, req, out); err != nil {
		return nil, err
	}
	return out, nil
}

func (c *AppAuthIssuerClient) ExchangeCode(ctx context.Context, code, redirectURI, codeVerifier string) (*AppAuthTokens, error) {
	if code == "" {
		return nil, validationError("code must not be empty.")
	}
	if redirectURI == "" {
		return nil, validationError("redirectURI must not be empty.")
	}
	if codeVerifier == "" {
		return nil, validationError("codeVerifier must not be empty.")
	}
	form := url.Values{
		"grant_type":    {"authorization_code"},
		"code":          {code},
		"redirect_uri":  {redirectURI},
		"code_verifier": {codeVerifier},
	}
	req, err := c.newFormRequest(ctx, "/token", form)
	if err != nil {
		return nil, err
	}
	out := new(AppAuthTokens)
	if err := c.do(ctx, req, out); err != nil {
		return nil, err
	}
	return out, nil
}

func (c *AppAuthIssuerClient) Refresh(ctx context.Context, refreshToken, scope string) (*AppAuthTokens, error) {
	if refreshToken == "" {
		return nil, validationError("refreshToken must not be empty.")
	}
	form := url.Values{
		"grant_type":    {"refresh_token"},
		"refresh_token": {refreshToken},
	}
	if scope != "" {
		form.Set("scope", scope)
	}
	req, err := c.newFormRequest(ctx, "/token", form)
	if err != nil {
		return nil, err
	}
	out := new(AppAuthTokens)
	if err := c.do(ctx, req, out); err != nil {
		return nil, err
	}
	return out, nil
}

func (c *AppAuthIssuerClient) GetUserInfo(ctx context.Context, accessToken string) (*AppAuthUserInfo, error) {
	if accessToken == "" {
		return nil, validationError("accessToken must not be empty.")
	}
	req, err := c.newRequest(ctx, http.MethodGet, "/userinfo", nil, "Bearer "+accessToken)
	if err != nil {
		return nil, err
	}
	out := new(AppAuthUserInfo)
	if err := c.do(ctx, req, out); err != nil {
		return nil, err
	}
	return out, nil
}

func (c *AppAuthIssuerClient) Introspect(ctx context.Context, token string) (*AppAuthIntrospection, error) {
	if token == "" {
		return nil, validationError("token must not be empty.")
	}
	form := url.Values{"token": {token}}
	req, err := c.newFormRequest(ctx, "/introspect", form)
	if err != nil {
		return nil, err
	}
	out := new(AppAuthIntrospection)
	if err := c.do(ctx, req, out); err != nil {
		return nil, err
	}
	return out, nil
}

func (c *AppAuthIssuerClient) Revoke(ctx context.Context, token string) error {
	if token == "" {
		return validationError("token must not be empty.")
	}
	form := url.Values{"token": {token}}
	req, err := c.newFormRequest(ctx, "/revoke", form)
	if err != nil {
		return err
	}
	return c.do(ctx, req, nil)
}

func (c *AppAuthIssuerClient) newFormRequest(ctx context.Context, path string, form url.Values) (*http.Request, error) {
	encoded := form.Encode()
	req, err := c.newRequest(ctx, http.MethodPost, path, strings.NewReader(encoded), c.basicAuth)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Content-Type", oauthFormContentType)
	req.ContentLength = int64(len(encoded))
	return req, nil
}

func (c *AppAuthIssuerClient) newRequest(ctx context.Context, method, path string, body io.Reader, auth string) (*http.Request, error) {
	if ctx == nil {
		ctx = context.Background()
	}
	if err := ctx.Err(); err != nil {
		return nil, contextError(ctx, err)
	}
	req, err := http.NewRequestWithContext(ctx, method, c.issuer+path, body)
	if err != nil {
		return nil, invalidRequestError("Failed to prepare request: "+err.Error(), err)
	}
	req.Header.Set("Accept", mediaJSON)
	if auth != "" {
		req.Header.Set("Authorization", auth)
	}
	return req, nil
}

func (c *AppAuthIssuerClient) do(ctx context.Context, req *http.Request, out any) error {
	if ctx == nil {
		ctx = context.Background()
	}
	resp, err := c.http.Do(req)
	if err != nil {
		if ctx.Err() != nil {
			return contextError(ctx, err)
		}
		var netErr net.Error
		if errors.As(err, &netErr) && netErr.Timeout() {
			return timeoutError("The issuer did not respond in time.", err)
		}
		return networkError(err)
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 200 && resp.StatusCode <= 299 {
		body, readErr := io.ReadAll(resp.Body)
		if readErr != nil {
			if ctx.Err() != nil {
				return contextError(ctx, readErr)
			}
			return networkError(readErr)
		}
		if out == nil {
			if resp.StatusCode == http.StatusNoContent || isBlankJSON(body) {
				return nil
			}
			if !json.Valid(body) {
				return parseError("The issuer returned malformed JSON.", resp.StatusCode, nil)
			}
			return nil
		}
		return decodeBody(body, resp.StatusCode, out)
	}
	body, _ := io.ReadAll(io.LimitReader(resp.Body, maxErrorBody))
	return parseAppAuthError(resp, body)
}

func parseAppAuthError(resp *http.Response, body []byte) *SdkError {
	var parsed appAuthProtocolError
	if len(body) > 0 && firstJSONByte(body) == '{' {
		_ = json.Unmarshal(body, &parsed)
	}
	code := parsed.Error
	if code == "" {
		code = "issuer_error"
	}
	message := parsed.Description
	if message == "" {
		message = statusMessage(resp)
	}
	err := NewSdkError(KindHTTP, code, message, resp.StatusCode, nil)
	err.RequestID = resp.Header.Get(HeaderRequestID)
	if len(body) > 0 {
		err.Body = append([]byte(nil), body...)
	}
	if secs, ok := retryAfterSeconds(resp.Header.Get(HeaderRetryAfter), time.Now()); ok {
		err.RetryAfterSeconds = secs
		err.HasRetryAfter = true
	}
	return err
}
