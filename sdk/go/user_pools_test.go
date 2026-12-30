package terrascale

import (
	"context"
	"errors"
	"fmt"
	"os"
	"strings"
	"testing"
	"time"
)

func poolErrorCode(err error) string {
	var failure *SdkError
	if errors.As(err, &failure) {
		return failure.Code
	}
	return fmt.Sprint(err)
}

func TestUserPoolsOnRealServers(t *testing.T) {
	urls, key, project := strings.Split(os.Getenv("TERRASCALE_TEST_URLS"), ","), os.Getenv("TERRASCALE_TEST_KEY"), os.Getenv("TERRASCALE_TEST_PROJECT")
	if urls[0] == "" {
		t.Skip("set TERRASCALE_TEST_URLS, TERRASCALE_TEST_KEY and TERRASCALE_TEST_PROJECT to run against real servers")
	}
	ctx, cancel := context.WithTimeout(context.Background(), time.Minute)
	defer cancel()
	open := func(url string) *UserPool {
		client, err := NewClient(ClientOptions{URL: url, APIKey: key})
		if err != nil {
			t.Fatal(err)
		}
		return client.UserPool(project, "go_sdk")
	}
	pool, other := open(urls[0]), open(urls[len(urls)-1])
	seconds := 120
	info, err := pool.Save(ctx, SaveUserPoolOptions{AccessTokenSeconds: &seconds})
	if err != nil || info.Settings.AccessTokenSeconds != 120 {
		t.Fatalf("save: %v %v", info, err)
	}
	imported, err := pool.Import(ctx, []PoolImportUser{{ID: "old-1", Email: "old@example.com", EmailVerified: true, PasswordHash: "AQAAAAIAAYagAAAAED4Z+SN3FEgrI0ornab02PldKTIaT9LXYxYBpO0ai+DLMd4MmnwduQFRZ8KX3ASqgw=="}}, PoolImportOptions{})
	if err != nil || imported.Created != 1 {
		t.Fatalf("import: %+v %v", imported, err)
	}
	found, err := other.FindUserByEmail(ctx, "OLD@example.com")
	if err != nil || found.ID != "old-1" || !found.EmailVerified {
		t.Fatalf("find: %+v %v", found, err)
	}
	if _, err := pool.FindUserByEmail(ctx, "none@example.com"); poolErrorCode(err) != CodeUserNotFound {
		t.Fatalf("missing user: %v", err)
	}
	if _, err := pool.SignIn(ctx, PoolSignIn{Identifier: "old@example.com", Password: "wrong"}); poolErrorCode(err) != CodeInvalidCredentials {
		t.Fatalf("wrong password: %v", err)
	}
	signed, err := pool.SignIn(ctx, PoolSignIn{Identifier: "old@example.com", Password: "correct horse battery", Client: &PoolClientInfo{IP: "203.0.113.7"}})
	if err != nil || signed.Status != PoolSignedIn {
		t.Fatalf("sign in: %v %v", signed, err)
	}
	if text := fmt.Sprintf("%v %+v", *signed.Session, *signed.Session); strings.Contains(text, signed.Session.RefreshToken) || strings.Contains(text, signed.Session.AccessToken) {
		t.Fatal("a session prints its tokens")
	}
	told := make(chan PoolRevocation, 4)
	verifier, err := other.NewVerifier(ctx, PoolVerifierOptions{OnRevoked: func(r PoolRevocation) { told <- r }})
	if err != nil {
		t.Fatal(err)
	}
	defer verifier.Close()
	claims, err := verifier.Verify(ctx, signed.Session.AccessToken)
	if err != nil || claims.UserID != "old-1" || claims.Email != "old@example.com" {
		t.Fatalf("verify: %+v %v", claims, err)
	}
	started := time.Now()
	for range 1000 {
		if _, err := verifier.Verify(ctx, signed.Session.AccessToken); err != nil {
			t.Fatal(err)
		}
	}
	t.Logf("1000 local verifications took %v", time.Since(started))
	if _, err := pool.RotateKeys(ctx); err != nil {
		t.Fatal(err)
	}
	next, err := pool.RefreshSession(ctx, signed.Session.RefreshToken, nil)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := verifier.Verify(ctx, next.AccessToken); err != nil {
		t.Fatalf("a token of the new key: %v", err)
	}
	if _, err := verifier.Verify(ctx, next.AccessToken[:len(next.AccessToken)-4]+"AAAA"); poolErrorCode(err) != CodeInvalidSession {
		t.Fatalf("forged: %v", err)
	}
	revokedAt := time.Now()
	if count, err := pool.RevokeUserSessions(ctx, "old-1"); err != nil || count != 1 {
		t.Fatalf("revoke: %d %v", count, err)
	}
	select {
	case r := <-told:
		t.Logf("the verifier on the other server knew after %v", time.Since(revokedAt))
		if r.UserID != "old-1" {
			t.Fatalf("revocation %+v", r)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("no revocation within 3 s")
	}
	if _, err := verifier.Verify(ctx, next.AccessToken); poolErrorCode(err) != CodeInvalidSession {
		t.Fatalf("a revoked session: %v", err)
	}
	fresh, err := pool.SignUp(ctx, PoolSignUp{Email: "new@example.com", Password: "correct horse battery"})
	if err != nil || fresh.Session == nil || fresh.Verification == nil {
		t.Fatalf("sign up: %v %v", fresh, err)
	}
	verifier.mu.Lock()
	verifier.fresh = time.Time{}
	verifier.revoked = map[string]time.Time{}
	verifier.mu.Unlock()
	if _, err := verifier.Verify(ctx, next.AccessToken); poolErrorCode(err) != CodeInvalidSession {
		t.Fatalf("a stale verifier must ask the server: %v", err)
	}
	if verified, err := other.VerifyEmail(ctx, PoolEmailVerification{Token: fresh.Verification.Token, AccessToken: fresh.Session.AccessToken}); err != nil || !verified.EmailVerified {
		t.Fatalf("verify email: %v", err)
	}
	if delivery, err := pool.StartPasswordReset(ctx, "nobody@example.com", nil); err != nil || delivery != nil {
		t.Fatalf("reset of an unknown user: %v %v", delivery, err)
	}
	setup, err := pool.StartTOTP(ctx, fresh.Session.AccessToken)
	if err != nil || !strings.HasPrefix(setup.URI, "otpauth://") {
		t.Fatalf("totp: %v", err)
	}
	access := fresh.Session.AccessToken
	if named, err := pool.UpdateOwnName(ctx, access, "New"); err != nil || named.Name != "New" {
		t.Fatalf("own name: %v %v", named, err)
	}
	enabled := true
	if _, err := pool.Save(ctx, SaveUserPoolOptions{EmailSignInEnabled: &enabled}); err != nil {
		t.Fatal(err)
	}
	mail, err := pool.StartEmailSignIn(ctx, PoolEmailSignIn{Identifier: "new@example.com"})
	if err != nil || mail.Delivery == nil {
		t.Fatalf("email sign-in: %v %v", mail, err)
	}
	if text := fmt.Sprintf("%v %+v", *mail, *mail.Delivery); strings.Contains(text, mail.Delivery.Code) || strings.Contains(text, mail.Delivery.Token) || strings.Contains(text, mail.ChallengeToken) {
		t.Fatal("an email sign-in prints its secrets")
	}
	byMail, err := other.FinishEmailSignIn(ctx, PoolEmailSignInFinish{ChallengeToken: mail.ChallengeToken, Code: mail.Delivery.Code})
	if err != nil || byMail.Status != PoolSignedIn {
		t.Fatalf("email code: %v %v", byMail, err)
	}
	if sessions, err := other.ListOwnSessions(ctx, access); err != nil || len(sessions) != 2 {
		t.Fatalf("own sessions: %+v %v", sessions, err)
	}
	if count, err := pool.SignOutEverywhere(ctx, access, true); err != nil || count != 1 {
		t.Fatalf("sign out everywhere: %d %v", count, err)
	}
	if data, err := pool.ExportOwnAccount(ctx, access); err != nil || data.User.Email != "new@example.com" || len(data.Events) == 0 {
		t.Fatalf("own data: %v", err)
	}
	if err := pool.SignOut(ctx, fresh.Session.RefreshToken); err != nil {
		t.Fatal(err)
	}
	if _, err := other.VerifySession(ctx, fresh.Session.AccessToken); poolErrorCode(err) != CodeInvalidSession {
		t.Fatalf("signed out: %v", err)
	}
	if err := pool.DeleteUser(ctx, "old-1"); err != nil {
		t.Fatal(err)
	}
	if err := pool.Delete(ctx, "go_sdk"); err != nil {
		t.Fatal(err)
	}
}
