package terrascale

import (
	"context"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func authStrPtr(s string) *string { return &s }
func authBoolPtr(b bool) *bool    { return &b }
func authIntPtr(i int) *int       { return &i }

func newAuthTestClient(t *testing.T, handler http.HandlerFunc) (*Client, *httptest.Server) {
	t.Helper()
	srv := httptest.NewServer(handler)
	t.Cleanup(srv.Close)
	c, err := NewClient(ClientOptions{URL: srv.URL, Token: "init-tok", MaxAttempts: 2})
	if err != nil {
		t.Fatal(err)
	}
	return c, srv
}

func readAuthJSONMap(t *testing.T, r *http.Request) map[string]any {
	t.Helper()
	raw, err := io.ReadAll(r.Body)
	if err != nil {
		t.Fatal(err)
	}
	var m map[string]any
	if err := json.Unmarshal(raw, &m); err != nil {
		t.Fatalf("invalid json body %q: %v", string(raw), err)
	}
	return m
}

func writeAuthJSON(w http.ResponseWriter, status int, body string) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(status)
	_, _ = io.WriteString(w, body)
}

func TestSocialStartURLValidation(t *testing.T) {
	c, err := NewClient(ClientOptions{URL: "https://api.example.com"})
	if err != nil {
		t.Fatal(err)
	}
	u, err := c.Auth().SocialStartURL(SocialGitHub, "")
	if err != nil || u != "https://api.example.com/auth/social/github/start" {
		t.Fatalf("empty next: got %q, %v", u, err)
	}
	u, err = c.Auth().SocialStartURL(SocialGoogle, "/dashboard?tab=1")
	if err != nil || !strings.Contains(u, "next=%2Fdashboard%3Ftab%3D1") {
		t.Fatalf("valid next: got %q, %v", u, err)
	}
	u, err = c.Auth().SocialStartURL(SocialGoogle, "/")
	if err != nil || !strings.HasSuffix(u, "next=%2F") {
		t.Fatalf("root next: got %q, %v", u, err)
	}
	bad := []string{
		"//evil.example",
		"https://evil.example/a",
		"/foo\\bar",
		"/foo\nbar",
		"/foo\x00bar",
		"/foo\x7fbar",
		"/foo\u0085bar",
		"/" + strings.Repeat("a", 2048),
	}
	for _, next := range bad {
		_, err := c.Auth().SocialStartURL(SocialGoogle, next)
		sdkErr, ok := AsSdkError(err)
		if !ok || sdkErr.Code != CodeInvalidReturnURL || sdkErr.Kind != KindInvalid {
			t.Fatalf("next=%q: got %v, want %s", next, err, CodeInvalidReturnURL)
		}
	}
}

func TestLoginResponseStrictJSON(t *testing.T) {
	var okAuth LoginResponse
	if err := json.Unmarshal([]byte(`{"token":"t1","user":{"id":"u1","email":"a@b.c","name":"A","createdAt":"2026-01-01T00:00:00Z"}}`), &okAuth); err != nil {
		t.Fatal(err)
	}
	if okAuth.IsMfaChallenge() || okAuth.Auth == nil || okAuth.Auth.Token != "t1" {
		t.Fatalf("unexpected auth: %+v", okAuth)
	}

	var okFalse LoginResponse
	if err := json.Unmarshal([]byte(`{"mfaRequired":false,"token":"t2","user":{"id":"u1"}}`), &okFalse); err != nil {
		t.Fatal(err)
	}
	if okFalse.IsMfaChallenge() || okFalse.Auth.Token != "t2" {
		t.Fatalf("unexpected false mfa: %+v", okFalse)
	}

	var okMfa LoginResponse
	if err := json.Unmarshal([]byte(`{"mfaRequired":true,"challengeToken":"ch1"}`), &okMfa); err != nil {
		t.Fatal(err)
	}
	if !okMfa.IsMfaChallenge() || okMfa.Challenge.ChallengeToken != "ch1" {
		t.Fatalf("unexpected mfa: %+v", okMfa)
	}

	m := LoginResponse{Challenge: &MfaChallengeResponse{MfaRequired: false, ChallengeToken: "ch2"}}
	b, err := json.Marshal(m)
	if err != nil {
		t.Fatal(err)
	}
	if string(b) != `{"mfaRequired":true,"challengeToken":"ch2"}` {
		t.Fatalf("unexpected marshal: %s", string(b))
	}

	bad := []string{
		`[]`,
		`{"mfaRequired":"true","challengeToken":"ch1"}`,
		`{"mfaRequired":1,"challengeToken":"ch1"}`,
		`{"mfaRequired":null,"token":"t1"}`,
		`{"mfaRequired":true}`,
		`{"mfaRequired":true,"challengeToken":""}`,
		`{"mfaRequired":false,"user":{"id":"u1"}}`,
		`{"user":{"id":"u1"}}`,
		`{"token":"t1"} trailing`,
	}
	for _, raw := range bad {
		var r LoginResponse
		if err := json.Unmarshal([]byte(raw), &r); err == nil {
			t.Fatalf("expected error for %s", raw)
		}
	}
}

func TestDeleteIdempotencyOnAuth(t *testing.T) {
	var socialCalls, sessionCalls atomic.Int32
	c, _ := newAuthTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.Method == http.MethodDelete && r.URL.Path == "/auth/social/github":
			if socialCalls.Add(1) == 1 {
				writeAuthJSON(w, http.StatusServiceUnavailable, `{"code":"service_unavailable","message":"retry"}`)
				return
			}
			writeAuthJSON(w, http.StatusOK, `{"provider":"github","unlinked":true}`)
		case r.Method == http.MethodDelete && r.URL.Path == "/auth/sessions/s1":
			if sessionCalls.Add(1) == 1 {
				writeAuthJSON(w, http.StatusServiceUnavailable, `{"code":"service_unavailable","message":"retry"}`)
				return
			}
			writeAuthJSON(w, http.StatusOK, `{"deleted":true}`)
		default:
			t.Fatalf("unexpected %s %s", r.Method, r.URL.Path)
		}
	})
	if _, err := c.Auth().UnlinkSocialIdentity(t.Context(), SocialGitHub); err != nil {
		t.Fatal(err)
	}
	if _, err := c.Auth().RevokeSession(t.Context(), "s1"); err != nil {
		t.Fatal(err)
	}
	if socialCalls.Load() != 2 || sessionCalls.Load() != 2 {
		t.Fatalf("expected retries: social=%d session=%d", socialCalls.Load(), sessionCalls.Load())
	}
}

func TestFeatureGatesValidationAndCreateDefault(t *testing.T) {
	var gotBody map[string]any
	c, _ := newAuthTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodPut && r.URL.Path == "/projects/p1/auth/features/passkeys" {
			gotBody = readAuthJSONMap(t, r)
			w.WriteHeader(http.StatusNoContent)
			return
		}
		t.Fatalf("unexpected %s %s", r.Method, r.URL.Path)
	})
	f := c.Auth().Features("p1")
	if _, err := f.Evaluate(t.Context(), "k", authStrPtr("   ")); err == nil {
		t.Fatal("expected error for blank tenant on Evaluate")
	}
	if err := f.SetOverride(t.Context(), "k", "", true); err == nil {
		t.Fatal("expected error for blank tenant on SetOverride")
	}
	if err := f.RemoveOverride(t.Context(), "k", " \t "); err == nil {
		t.Fatal("expected error for blank tenant on RemoveOverride")
	}
	if err := f.CreateDefault(t.Context(), "passkeys", true); err != nil {
		t.Fatal(err)
	}
	if gotBody["enabled"] != true || gotBody["createOnly"] != true {
		t.Fatalf("unexpected createDefault body: %+v", gotBody)
	}
}

func TestMfaAccountsEmailChangeLoginPage(t *testing.T) {
	c, _ := newAuthTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.Method + " " + r.URL.Path {
		case "POST /auth/mfa/recovery-codes":
			b := readAuthJSONMap(t, r)
			if b["password"] != "pw" || b["code"] != "123456" {
				t.Fatalf("unexpected mfa body: %+v", b)
			}
			writeAuthJSON(w, 200, `{"recoveryCodes":["rc-1","rc-2"]}`)
		case "POST /auth/accounts/find":
			b := readAuthJSONMap(t, r)
			accts := b["accounts"].([]any)
			if len(accts) != 2 || accts[0] != "a@x.com" {
				t.Fatalf("unexpected find body: %+v", b)
			}
			writeAuthJSON(w, 200, `{"items":[{"id":"u1","email":"a@x.com","name":"A","createdAt":"2026-01-01T00:00:00Z"}]}`)
		case "POST /auth/email-change":
			b := readAuthJSONMap(t, r)
			if b["newEmail"] != "new@x.com" || b["password"] != "pw" || b["code"] != "999" {
				t.Fatalf("unexpected email-change body: %+v", b)
			}
			writeAuthJSON(w, 200, `{"pending":true,"newEmail":"new@x.com","expiresAt":"2026-01-02T00:00:00Z"}`)
		case "POST /auth/email-change/confirm":
			b := readAuthJSONMap(t, r)
			if b["code"] != "confirm-code" {
				t.Fatalf("unexpected confirm body: %+v", b)
			}
			writeAuthJSON(w, 200, `{"email":"new@x.com","revokedSessions":2}`)
		case "GET /projects/p1/auth/page":
			writeAuthJSON(w, 200, `{"projectId":"p1","customized":true,"branding":{"brandName":"Acme"},"methods":{"password":true,"emailCode":false,"magicLink":true,"passkey":true,"google":false,"gitHub":true},"availableMethods":["password","gitHub"]}`)
		case "PUT /projects/p1/auth/page":
			b := readAuthJSONMap(t, r)
			methods := b["methods"].(map[string]any)
			if _, ok := methods["gitHub"]; !ok {
				t.Fatalf("expected gitHub key in methods: %+v", methods)
			}
			if _, bad := methods["github"]; bad {
				t.Fatalf("unexpected lowercase github key: %+v", methods)
			}
			writeAuthJSON(w, 200, `{"projectId":"p1","customized":true,"branding":{"brandName":"Acme"},"methods":{"gitHub":true},"availableMethods":["gitHub"]}`)
		case "DELETE /projects/p1/auth/page":
			writeAuthJSON(w, 200, `{"projectId":"p1","customized":false,"branding":{},"methods":{},"availableMethods":["password"]}`)
		default:
			t.Fatalf("unexpected %s %s", r.Method, r.URL.Path)
		}
	})

	codes, err := c.Auth().RegenerateMfaRecoveryCodes(t.Context(), MfaDisableInput{Password: authStrPtr("pw"), Code: "123456"})
	if err != nil || len(codes.RecoveryCodes) != 2 {
		t.Fatalf("regen mfa: %+v, %v", codes, err)
	}
	if _, err := c.Auth().FindAccounts(t.Context(), nil); err == nil {
		t.Fatal("expected error for nil accounts")
	}
	users, err := c.Auth().FindAccounts(t.Context(), []string{"a@x.com", "b@x.com"})
	if err != nil || len(users) != 1 || users[0].ID != "u1" {
		t.Fatalf("find accounts: %+v, %v", users, err)
	}
	pending, err := c.Auth().RequestEmailChange(t.Context(), "new@x.com", &AccountStepUp{Password: authStrPtr("pw"), Code: authStrPtr("999")})
	if err != nil || !pending.Pending {
		t.Fatalf("request email change: %+v, %v", pending, err)
	}
	changed, err := c.Auth().ConfirmEmailChange(t.Context(), "confirm-code")
	if err != nil || changed.RevokedSessions != 2 {
		t.Fatalf("confirm email change: %+v, %v", changed, err)
	}
	lp := c.Auth().LoginPage("p1")
	if lp.ProjectID() != "p1" {
		t.Fatalf("unexpected project id: %s", lp.ProjectID())
	}
	got, err := lp.Get(t.Context())
	if err != nil || !got.Methods.GitHub {
		t.Fatalf("login page get: %+v, %v", got, err)
	}
	updated, err := lp.Update(t.Context(), LoginPageBranding{BrandName: "Acme"}, LoginPageMethods{GitHub: true})
	if err != nil || !updated.Methods.GitHub {
		t.Fatalf("login page update: %+v, %v", updated, err)
	}
	reset, err := lp.Reset(t.Context())
	if err != nil || reset.Customized {
		t.Fatalf("login page reset: %+v, %v", reset, err)
	}
}

func TestPasskeysAndPasswordless(t *testing.T) {
	c, _ := newAuthTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.Method + " " + r.URL.Path {
		case "POST /auth/passkeys/login/options":
			writeAuthJSON(w, 200, `{"challengeId":"cid1","challenge":"ch","rpId":"example.com","timeoutMs":60000,"userVerification":"preferred","allowCredentials":[]}`)
		case "POST /auth/passkeys/login/verify":
			b := readAuthJSONMap(t, r)
			if b["clientDataJson"] != "cdj" {
				t.Fatalf("unexpected clientDataJson: %+v", b)
			}
			writeAuthJSON(w, 200, `{"token":"pk-tok","user":{"id":"u1","email":"a@b.c","name":"A","createdAt":"2026-01-01T00:00:00Z"}}`)
		case "GET /auth/passkeys":
			writeAuthJSON(w, 200, `{"items":[{"id":"k1","name":"Key","createdAt":"2026-01-01T00:00:00Z"}]}`)
		case "POST /auth/passkeys/register/options":
			writeAuthJSON(w, 200, `{"challengeId":"rid1","challenge":"ch","rp":{"id":"ex","name":"Ex"},"user":{"id":"u1","name":"a","displayName":"A"},"pubKeyCredParams":[{"type":"public-key","alg":-7}],"excludeCredentials":[],"timeoutMs":60000,"attestation":"none"}`)
		case "POST /auth/passkeys/register/verify":
			writeAuthJSON(w, 200, `{"id":"k2","name":"New","createdAt":"2026-01-01T00:00:00Z"}`)
		case "PATCH /auth/passkeys/k2":
			b := readAuthJSONMap(t, r)
			if b["name"] != "Renamed" {
				t.Fatalf("unexpected rename body: %+v", b)
			}
			writeAuthJSON(w, 200, `{"id":"k2","name":"Renamed","createdAt":"2026-01-01T00:00:00Z"}`)
		case "DELETE /auth/passkeys/k2":
			writeAuthJSON(w, 200, `{"deleted":true}`)
		case "POST /auth/login/code":
			writeAuthJSON(w, 200, `{"accepted":true,"message":"sent"}`)
		case "POST /auth/login/code/verify":
			writeAuthJSON(w, 200, `{"token":"code-tok","user":{"id":"u1"}}`)
		case "POST /auth/login/magic":
			writeAuthJSON(w, 200, `{"accepted":true,"message":"sent"}`)
		case "POST /auth/login/magic/verify":
			b := readAuthJSONMap(t, r)
			if b["token"] == "mfa-magic" {
				writeAuthJSON(w, 200, `{"mfaRequired":true,"challengeToken":"mfa-ch"}`)
				return
			}
			writeAuthJSON(w, 200, `{"token":"magic-tok","user":{"id":"u1"}}`)
		default:
			t.Fatalf("unexpected %s %s", r.Method, r.URL.Path)
		}
	})

	ctx := t.Context()
	opts, err := c.Auth().BeginPasskeyLogin(ctx, authStrPtr("a@b.c"))
	if err != nil || opts.ChallengeID != "cid1" {
		t.Fatalf("begin passkey login: %+v, %v", opts, err)
	}
	login, err := c.Auth().CompletePasskeyLogin(ctx, PasskeyLoginVerifyRequest{
		ChallengeID: "cid1", CredentialID: "cred", ClientDataJSON: "cdj", AuthenticatorData: "ad", Signature: "sig",
	}, &SessionOptions{PersistToken: authBoolPtr(true)})
	if err != nil || login.Auth.Token != "pk-tok" || c.Token() != "pk-tok" {
		t.Fatalf("complete passkey login: %+v, tok=%q, err=%v", login, c.Token(), err)
	}
	keys, err := c.Auth().ListPasskeys(ctx)
	if err != nil || len(keys) != 1 {
		t.Fatalf("list passkeys: %+v, %v", keys, err)
	}
	regOpts, err := c.Auth().BeginPasskeyRegister(ctx, nil)
	if err != nil || regOpts.ChallengeID != "rid1" {
		t.Fatalf("begin passkey register: %+v, %v", regOpts, err)
	}
	pk, err := c.Auth().CompletePasskeyRegister(ctx, PasskeyRegisterVerifyRequest{
		ChallengeID: "rid1", Name: authStrPtr("New"), CredentialID: "cred2", ClientDataJSON: "cdj", AttestationObject: "ao",
	})
	if err != nil || pk.ID != "k2" {
		t.Fatalf("complete passkey register: %+v, %v", pk, err)
	}
	pk, err = c.Auth().RenamePasskey(ctx, "k2", "Renamed")
	if err != nil || pk.Name != "Renamed" {
		t.Fatalf("rename passkey: %+v, %v", pk, err)
	}
	del, err := c.Auth().DeletePasskey(ctx, "k2")
	if err != nil || !del.Deleted {
		t.Fatalf("delete passkey: %+v, %v", del, err)
	}
	if _, err := c.Auth().RequestLoginCode(ctx, "a@b.c"); err != nil {
		t.Fatal(err)
	}
	if _, err := c.Auth().VerifyLoginCode(ctx, "a@b.c", "123456", &SessionOptions{PersistToken: authBoolPtr(true)}); err != nil || c.Token() != "code-tok" {
		t.Fatalf("verify login code: tok=%q err=%v", c.Token(), err)
	}
	if _, err := c.Auth().RequestMagicLink(ctx, "a@b.c"); err != nil {
		t.Fatal(err)
	}
	if _, err := c.Auth().VerifyMagicLink(ctx, "tok", &SessionOptions{PersistToken: authBoolPtr(true)}); err != nil || c.Token() != "magic-tok" {
		t.Fatalf("verify magic link: tok=%q err=%v", c.Token(), err)
	}
	mfaRes, err := c.Auth().VerifyMagicLink(ctx, "mfa-magic", &SessionOptions{PersistToken: authBoolPtr(true)})
	if err != nil || !mfaRes.IsMfaChallenge() || c.Token() != "magic-tok" {
		t.Fatalf("verify magic link mfa: %+v tok=%q err=%v", mfaRes, c.Token(), err)
	}
}

func TestAppAuthAdminClient(t *testing.T) {
	var seen []string
	var delCalls atomic.Int32
	c, _ := newAuthTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		seen = append(seen, r.Method+" "+r.URL.RequestURI())
		const clientJSON = `{"id":"c1","name":"Web","issuer":"https://iss.example","redirectUris":["https://app/cb"],"scopes":["openid"],"createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z"}`
		const credsJSON = `{"client":` + clientJSON + `,"clientSecret":"sec-1"}`
		const userJSON = `{"id":"u1","email":"u@x.com","emailVerified":true,"disabled":false,"createdAt":"2026-01-01T00:00:00Z","activeSessions":1}`
		const keysJSON = `{"items":[{"kid":"k1","status":"active"}],"rotatableAt":"2026-01-02T00:00:00Z"}`
		switch r.Method + " " + r.URL.Path {
		case "GET /projects/p1/apps/a1/auth/clients":
			writeAuthJSON(w, 200, `{"items":[`+clientJSON+`]}`)
		case "POST /projects/p1/apps/a1/auth/clients":
			writeAuthJSON(w, 200, credsJSON)
		case "GET /projects/p1/apps/a1/auth/clients/c1":
			writeAuthJSON(w, 200, clientJSON)
		case "PATCH /projects/p1/apps/a1/auth/clients/c1":
			writeAuthJSON(w, 200, clientJSON)
		case "POST /projects/p1/apps/a1/auth/clients/c1/rotate-secret":
			b := readAuthJSONMap(t, r)
			if b["graceSeconds"] != float64(2) {
				t.Fatalf("expected ceiling graceSeconds=2, got %+v", b)
			}
			writeAuthJSON(w, 200, credsJSON)
		case "DELETE /projects/p1/apps/a1/auth/clients/c1":
			if delCalls.Add(1) == 1 {
				writeAuthJSON(w, 503, `{"code":"service_unavailable"}`)
				return
			}
			writeAuthJSON(w, 200, `{"id":"c1"}`)
		case "GET /projects/p1/apps/a1/auth/keys":
			writeAuthJSON(w, 200, keysJSON)
		case "POST /projects/p1/apps/a1/auth/keys/rotate":
			b := readAuthJSONMap(t, r)
			if b["retirePrevious"] != true {
				t.Fatalf("expected retirePrevious=true, got %+v", b)
			}
			writeAuthJSON(w, 200, keysJSON)
		case "GET /projects/p1/apps/a1/users":
			writeAuthJSON(w, 200, `{"items":[`+userJSON+`],"nextCursor":"cur2"}`)
		case "GET /projects/p1/apps/a1/users/u1":
			writeAuthJSON(w, 200, userJSON)
		case "POST /projects/p1/apps/a1/users/u1/disable":
			writeAuthJSON(w, 200, userJSON)
		case "POST /projects/p1/apps/a1/users/u1/enable":
			writeAuthJSON(w, 200, userJSON)
		case "POST /projects/p1/apps/a1/users/u1/revoke-sessions":
			writeAuthJSON(w, 200, userJSON)
		case "GET /projects/p1/apps/a1/users/u1/sessions":
			writeAuthJSON(w, 200, `{"userId":"u1","items":[{"sid":"s1","active":true}]}`)
		case "GET /projects/p1/apps/a1/users/u1/sessions/s1":
			writeAuthJSON(w, 200, `{"sid":"s1","active":true}`)
		default:
			t.Fatalf("unexpected %s %s", r.Method, r.URL.Path)
		}
	})

	adm := c.AppAuth("p1", "a1")
	if adm.ProjectID() != "p1" || adm.App() != "a1" {
		t.Fatalf("unexpected ids: %s %s", adm.ProjectID(), adm.App())
	}
	ctx := t.Context()
	if _, err := adm.ListClients(ctx); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.CreateClient(ctx, CreateAppAuthClientRequest{Name: "Web", RedirectURIs: []string{"https://app/cb"}}); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.GetClient(ctx, "c1"); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.UpdateClient(ctx, "c1", UpdateAppAuthClientRequest{Name: authStrPtr("Web2")}); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.RotateClientSecret(ctx, "c1", 1500*time.Millisecond); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.RotateClientSecret(ctx, "c1", -time.Second); err == nil {
		t.Fatal("expected error for negative grace")
	}
	if _, err := adm.DeleteClient(ctx, "c1"); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.ListSigningKeys(ctx); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.RotateSigningKey(ctx, true); err != nil {
		t.Fatal(err)
	}
	page, err := adm.ListUsers(ctx, nil)
	if err != nil || len(page.Items) != 1 || page.NextCursor != "cur2" {
		t.Fatalf("list users: %+v, %v", page, err)
	}
	if _, err := adm.ListUsers(ctx, &PageOptions{Limit: authIntPtr(10), Cursor: "abc"}); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.GetUser(ctx, "u1"); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.DisableUser(ctx, "u1"); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.EnableUser(ctx, "u1"); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.RevokeUserSessions(ctx, "u1"); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.ListUserSessions(ctx, "u1"); err != nil {
		t.Fatal(err)
	}
	if _, err := adm.GetUserSession(ctx, "u1", "s1"); err != nil {
		t.Fatal(err)
	}
	if delCalls.Load() != 2 {
		t.Fatalf("expected DeleteClient retry, got %d", delCalls.Load())
	}
	foundDefault := false
	foundCursor := false
	for _, s := range seen {
		if s == "GET /projects/p1/apps/a1/users?limit=50" {
			foundDefault = true
		}
		if s == "GET /projects/p1/apps/a1/users?limit=10&cursor=abc" {
			foundCursor = true
		}
	}
	if !foundDefault || !foundCursor {
		t.Fatalf("missing expected user queries in %v", seen)
	}
}

func TestAppAuthIssuerClient(t *testing.T) {
	if _, err := NewAppAuthIssuerClient(AppAuthIssuerOptions{Issuer: "https://iss.example?a=1", ClientID: "id", ClientSecret: "sec"}); err == nil {
		t.Fatal("expected query rejection")
	}
	const clientID = "id+1"
	const clientSecret = "sec/2=3"
	wantBasic := "Basic " + base64.StdEncoding.EncodeToString([]byte(url.QueryEscape(clientID)+":"+url.QueryEscape(clientSecret)))
	var revokeCalls atomic.Int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.Method + " " + r.URL.Path {
		case "GET /.well-known/openid-configuration":
			writeAuthJSON(w, 200, `{"issuer":"https://iss","authorization_endpoint":"https://iss/authorize","token_endpoint":"https://iss/token","userinfo_endpoint":"https://iss/userinfo","jwks_uri":"https://iss/jwks","revocation_endpoint":"https://iss/revoke","introspection_endpoint":"https://iss/introspect","scopes_supported":["openid"],"id_token_signing_alg_values_supported":["RS256"],"prompt_values_supported":["login"]}`)
		case "POST /token":
			if r.Header.Get("Authorization") != wantBasic {
				t.Fatalf("bad basic auth: %q, want %q", r.Header.Get("Authorization"), wantBasic)
			}
			if r.Header.Get("Content-Type") != "application/x-www-form-urlencoded" {
				t.Fatalf("bad content-type: %q", r.Header.Get("Content-Type"))
			}
			if err := r.ParseForm(); err != nil {
				t.Fatal(err)
			}
			if r.Form.Get("grant_type") == "authorization_code" && r.Form.Get("code") == "bad" {
				w.Header().Set("Retry-After", "7")
				writeAuthJSON(w, 429, `{"error":"slow_down","error_description":"too fast"}`)
				return
			}
			writeAuthJSON(w, 200, `{"access_token":"at1","token_type":"Bearer","expires_in":3600,"id_token":"id1","scope":"openid","refresh_token":"rt1"}`)
		case "GET /userinfo":
			if r.Header.Get("Authorization") != "Bearer at1" {
				t.Fatalf("bad bearer: %q", r.Header.Get("Authorization"))
			}
			writeAuthJSON(w, 200, `{"sub":"u1","email":"u@x.com","email_verified":true}`)
		case "POST /introspect":
			if r.Header.Get("Authorization") != wantBasic {
				t.Fatalf("bad basic auth on introspect")
			}
			writeAuthJSON(w, 200, `{"active":true,"sub":"u1","client_id":"id+1"}`)
		case "POST /revoke":
			if r.Header.Get("Authorization") != wantBasic {
				t.Fatalf("bad basic auth on revoke")
			}
			if revokeCalls.Add(1) == 1 {
				w.WriteHeader(http.StatusNoContent)
				return
			}
			writeAuthJSON(w, 200, `{"revoked":true}`)
		default:
			t.Fatalf("unexpected %s %s", r.Method, r.URL.Path)
		}
	}))
	defer srv.Close()

	issuer, err := NewAppAuthIssuerClient(AppAuthIssuerOptions{
		Issuer:       srv.URL + "/",
		ClientID:     clientID,
		ClientSecret: clientSecret,
	})
	if err != nil {
		t.Fatal(err)
	}
	if issuer.Issuer() != srv.URL || issuer.ClientID() != clientID {
		t.Fatalf("unexpected issuer/client: %s %s", issuer.Issuer(), issuer.ClientID())
	}

	auth, err := issuer.CreateAuthorization("https://app.example/cb", &AppAuthAuthorizationOptions{
		Prompt:    "login",
		MaxAge:    authIntPtr(60),
		UILocales: "en",
	})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(auth.URL, "scope=openid%20profile%20email") {
		t.Fatalf("expected %%20-encoded default scope in %s", auth.URL)
	}
	parsed, err := url.Parse(auth.URL)
	if err != nil {
		t.Fatal(err)
	}
	q := parsed.Query()
	sum := sha256.Sum256([]byte(auth.CodeVerifier))
	wantChallenge := base64.RawURLEncoding.EncodeToString(sum[:])
	if q.Get("code_challenge") != wantChallenge || q.Get("code_challenge_method") != "S256" {
		t.Fatalf("pkce mismatch: %q vs %q", q.Get("code_challenge"), wantChallenge)
	}
	if len(auth.CodeVerifier) != 64 || len(auth.State) != 32 || len(auth.Nonce) != 32 {
		t.Fatalf("unexpected entropy lengths: v=%d s=%d n=%d", len(auth.CodeVerifier), len(auth.State), len(auth.Nonce))
	}

	ctx := t.Context()
	if _, err := issuer.Discover(ctx); err != nil {
		t.Fatal(err)
	}
	tokens, err := issuer.ExchangeCode(ctx, "ok", "https://app.example/cb", auth.CodeVerifier)
	if err != nil || tokens.AccessToken != "at1" {
		t.Fatalf("exchange: %+v, %v", tokens, err)
	}
	if _, err := issuer.Refresh(ctx, "rt1", "openid"); err != nil {
		t.Fatal(err)
	}
	ui, err := issuer.GetUserInfo(ctx, "at1")
	if err != nil || ui.Sub != "u1" {
		t.Fatalf("userinfo: %+v, %v", ui, err)
	}
	intr, err := issuer.Introspect(ctx, "at1")
	if err != nil || !intr.Active {
		t.Fatalf("introspect: %+v, %v", intr, err)
	}
	if err := issuer.Revoke(ctx, "at1"); err != nil {
		t.Fatalf("revoke 204: %v", err)
	}
	if err := issuer.Revoke(ctx, "at1"); err != nil {
		t.Fatalf("revoke 200 json: %v", err)
	}
	_, err = issuer.ExchangeCode(ctx, "bad", "https://app.example/cb", auth.CodeVerifier)
	sdkErr, ok := AsSdkError(err)
	if !ok || sdkErr.Code != "slow_down" || sdkErr.Message != "too fast" || !sdkErr.HasRetryAfter || sdkErr.RetryAfterSeconds != 7 {
		t.Fatalf("unexpected oidc error: %+v", err)
	}
	if _, err := issuer.Discover(context.Background()); err != nil {
		t.Fatal(err)
	}
}

func TestNewAuthSecretRedaction(t *testing.T) {
	cases := []struct {
		name   string
		value  any
		logVal string
		secret string
	}{
		{
			name:   "AppAuthClientCredentials",
			value:  AppAuthClientCredentials{Client: AppAuthClientInfo{ID: "c1"}, ClientSecret: "super-secret-1"},
			logVal: AppAuthClientCredentials{Client: AppAuthClientInfo{ID: "c1"}, ClientSecret: "super-secret-1"}.LogValue().String(),
			secret: "super-secret-1",
		},
		{
			name:   "AppAuthTokens",
			value:  AppAuthTokens{AccessToken: "at-secret", IDToken: "id-secret", RefreshToken: "rt-secret"},
			logVal: AppAuthTokens{AccessToken: "at-secret", IDToken: "id-secret", RefreshToken: "rt-secret"}.LogValue().String(),
			secret: "at-secret",
		},
		{
			name:   "AppAuthAuthorization",
			value:  AppAuthAuthorization{URL: "https://x", State: "s", Nonce: "n", CodeVerifier: "verifier-secret"},
			logVal: AppAuthAuthorization{URL: "https://x", State: "s", Nonce: "n", CodeVerifier: "verifier-secret"}.LogValue().String(),
			secret: "verifier-secret",
		},
		{
			name:   "MfaRecoveryCodes",
			value:  MfaRecoveryCodes{RecoveryCodes: []string{"rc-secret"}},
			logVal: MfaRecoveryCodes{RecoveryCodes: []string{"rc-secret"}}.LogValue().String(),
			secret: "rc-secret",
		},
		{
			name:   "PasskeyLoginVerifyRequest",
			value:  PasskeyLoginVerifyRequest{ChallengeID: "cid-secret", CredentialID: "cred", Signature: "sig-secret"},
			logVal: PasskeyLoginVerifyRequest{ChallengeID: "cid-secret", CredentialID: "cred", Signature: "sig-secret"}.LogValue().String(),
			secret: "sig-secret",
		},
		{
			name:   "PasskeyRegisterVerifyRequest",
			value:  PasskeyRegisterVerifyRequest{ChallengeID: "rcid-secret", CredentialID: "cred"},
			logVal: PasskeyRegisterVerifyRequest{ChallengeID: "rcid-secret", CredentialID: "cred"}.LogValue().String(),
			secret: "rcid-secret",
		},
	}
	for _, tc := range cases {
		formatted := fmt.Sprintf("%+v", tc.value)
		if strings.Contains(formatted, tc.secret) {
			t.Fatalf("%s Format leaked secret: %s", tc.name, formatted)
		}
		if strings.Contains(tc.logVal, tc.secret) {
			t.Fatalf("%s LogValue leaked secret: %s", tc.name, tc.logVal)
		}
	}
}
