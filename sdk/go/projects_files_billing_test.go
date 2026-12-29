package terrascale

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func TestDeleteTenantAndResolveDatabasesIdempotent(t *testing.T) {
	var deleteAttempts atomic.Int32
	var resolveAttempts atomic.Int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		switch {
		case r.Method == http.MethodDelete && r.URL.Path == "/projects/proj1/tenants/ten1":
			if deleteAttempts.Add(1) == 1 {
				w.WriteHeader(http.StatusServiceUnavailable)
				_, _ = w.Write([]byte(`{"error":{"code":"service_unavailable","message":"retry"}}`))
				return
			}
			_, _ = w.Write([]byte(`{"id":"ten1","deleted":true}`))
		case r.Method == http.MethodPost && r.URL.Path == "/projects/proj1/database-directory/resolve":
			if resolveAttempts.Add(1) == 1 {
				w.WriteHeader(http.StatusServiceUnavailable)
				_, _ = w.Write([]byte(`{"error":{"code":"service_unavailable","message":"retry"}}`))
				return
			}
			_, _ = w.Write([]byte(`{"items":[]}`))
		default:
			t.Errorf("unexpected request %s %s", r.Method, r.URL.Path)
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	defer server.Close()

	client, err := NewClient(ClientOptions{URL: server.URL, APIKey: "ts_key_test", MaxAttempts: 2})
	if err != nil {
		t.Fatal(err)
	}
	tc := client.Tenancy("proj1")

	deleted, err := tc.DeleteTenant(context.Background(), "ten1")
	if err != nil {
		t.Fatalf("DeleteTenant failed: %v", err)
	}
	if !deleted.Deleted || deleted.ID != "ten1" || deleteAttempts.Load() != 2 {
		t.Fatalf("unexpected DeleteTenant result=%+v attempts=%d", deleted, deleteAttempts.Load())
	}

	page, err := tc.ResolveDatabases(context.Background(), []string{"db1"})
	if err != nil {
		t.Fatalf("ResolveDatabases failed: %v", err)
	}
	if page == nil || resolveAttempts.Load() != 2 {
		t.Fatalf("unexpected ResolveDatabases page=%+v attempts=%d", page, resolveAttempts.Load())
	}
}

func TestTenantTokenMinterCopyFilterFromKeyAndForTenant(t *testing.T) {
	const tenantID = "0123456789abcdef0123456789abcdef"
	const secret = "ts_key_0123456789abcdef"

	scopes := []string{"db:read", "webhooks:manage", "live:subscribe", "db:read"}
	now := time.Unix(1700000000, 0)
	minter, err := NewTenantTokenMinter(secret, "key_1", "proj_1", scopes, func() time.Time { return now })
	if err != nil {
		t.Fatalf("NewTenantTokenMinter failed: %v", err)
	}
	scopes[0] = "db:admin"

	tok, err := minter.Mint(tenantID, nil, 60*time.Second)
	if err != nil {
		t.Fatalf("Mint failed: %v", err)
	}
	if !strings.HasPrefix(tok, TenantTokenPrefix) {
		t.Fatalf("expected prefix %q, got %q", TenantTokenPrefix, tok)
	}
	parts := strings.Split(strings.TrimPrefix(tok, TenantTokenPrefix), ".")
	if len(parts) != 2 {
		t.Fatalf("expected signed token with 2 parts, got %d", len(parts))
	}
	if strings.Contains(tok, secret) {
		t.Fatal("minted token must not contain api key secret")
	}

	if _, err := NewTenantTokenMinter(secret, "key_1", "proj_1", []string{"webhooks:manage"}, nil); err == nil {
		t.Fatal("expected validation error when defaultScopes has no valid tenant token scopes")
	}

	var keyEnabled atomic.Bool
	keyEnabled.Store(true)
	var seenAuth []string
	var authCount atomic.Int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		switch r.URL.Path {
		case "/auth/key":
			if keyEnabled.Load() {
				_, _ = w.Write([]byte(`{"keyId":"key_1","projectId":"proj_1","name":"k","scopes":["db:read","webhooks:manage"],"tenantTokens":true,"projectDatabases":false}`))
			} else {
				_, _ = w.Write([]byte(`{"keyId":"key_1","projectId":"proj_1","name":"k","scopes":["db:read"],"tenantTokens":false}`))
			}
		case "/projects/proj_1/databases":
			auth := r.Header.Get("Authorization")
			seenAuth = append(seenAuth, auth)
			if authCount.Add(1) == 2 {
				w.WriteHeader(http.StatusUnauthorized)
				_, _ = w.Write([]byte(`{"error":{"code":"unauthorized","message":"expired"}}`))
				return
			}
			_, _ = w.Write([]byte(`{"items":[]}`))
		default:
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	defer server.Close()

	baseClient, err := NewClient(ClientOptions{URL: server.URL, APIKey: secret, MaxAttempts: 2})
	if err != nil {
		t.Fatal(err)
	}
	fromKey, err := NewTenantTokenMinterFromKey(context.Background(), baseClient, secret)
	if err != nil {
		t.Fatalf("NewTenantTokenMinterFromKey failed: %v", err)
	}
	fromKey.now = func() time.Time { return now }

	keyEnabled.Store(false)
	if _, err := NewTenantTokenMinterFromKey(context.Background(), baseClient, secret); err == nil {
		t.Fatal("expected error when key does not support tenant tokens")
	}

	derived, err := baseClient.ForTenant(fromKey, tenantID, []string{"db:read"}, 60*time.Second)
	if err != nil {
		t.Fatalf("ForTenant failed: %v", err)
	}
	if _, err := derived.Projects().ListDatabases(context.Background(), "proj_1", nil); err != nil {
		t.Fatalf("first derived call failed: %v", err)
	}
	now = now.Add(10 * time.Second)
	if _, err := derived.Projects().ListDatabases(context.Background(), "proj_1", nil); err != nil {
		t.Fatalf("second derived call failed: %v", err)
	}
	if len(seenAuth) < 3 {
		t.Fatalf("expected refresh after 401, got %d requests", len(seenAuth))
	}
	if seenAuth[0] != seenAuth[1] {
		t.Fatalf("expected cached token reuse before refresh window")
	}
	if seenAuth[2] == seenAuth[1] {
		t.Fatalf("expected refreshed token after 401")
	}
	for _, h := range seenAuth {
		if strings.Contains(h, secret) || !strings.HasPrefix(h, "Bearer "+TenantTokenPrefix) {
			t.Fatalf("unexpected Authorization header: %q", h)
		}
	}
}

func TestProjectsKeysTeamAndAudit(t *testing.T) {
	var bodies []string
	var lastAuditQuery string
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		raw, _ := io.ReadAll(r.Body)
		switch {
		case r.Method == http.MethodPost && r.URL.Path == "/projects/p1/keys/k1/functions-access":
			_, _ = w.Write([]byte(`{"id":"k1","projectId":"p1","name":"fn","prefix":"ts_key_a","createdAt":"2026-01-01T00:00:00Z","legacyFullAccess":false}`))
		case r.Method == http.MethodPatch && r.URL.Path == "/projects/p1/keys/k1":
			bodies = append(bodies, string(raw))
			_, _ = w.Write([]byte(`{"id":"k1","projectId":"p1","name":"k","prefix":"ts_key_a","createdAt":"2026-01-01T00:00:00Z"}`))
		case r.Method == http.MethodPost && r.URL.Path == "/projects/p1/keys":
			bodies = append(bodies, string(raw))
			_, _ = w.Write([]byte(`{"key":{"id":"k2","projectId":"p1","name":"k2","prefix":"ts_key_b","createdAt":"2026-01-01T00:00:00Z","legacyFullAccess":true},"secret":"ts_key_secret_xyz"}`))
		case r.Method == http.MethodGet && r.URL.Path == "/projects/p1/audit":
			lastAuditQuery = r.URL.RawQuery
			_, _ = w.Write([]byte(`{"items":[]}`))
		default:
			t.Errorf("unexpected request %s %s", r.Method, r.URL.Path)
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	defer server.Close()

	client, err := NewClient(ClientOptions{URL: server.URL, APIKey: "ts_key_test"})
	if err != nil {
		t.Fatal(err)
	}
	projects := client.Projects()

	if _, err := projects.AddFunctionsAccess(context.Background(), "p1", "k1"); err != nil {
		t.Fatalf("AddFunctionsAccess failed: %v", err)
	}
	if _, err := projects.UpdateKey(context.Background(), "p1", "k1", UpdateApiKeyRequest{Scopes: []string{}}); err != nil {
		t.Fatalf("UpdateKey empty scopes failed: %v", err)
	}
	if _, err := projects.UpdateKey(context.Background(), "p1", "k1", UpdateApiKeyRequest{}); err != nil {
		t.Fatalf("UpdateKey nil scopes failed: %v", err)
	}
	if _, err := projects.CreateKey(context.Background(), "p1", "legacy", &CreateApiKeyOptions{LegacyFullAccess: true, Tenants: &ApiKeyTenants{Mode: TenantAccessAll}}); err != nil {
		t.Fatalf("CreateKey failed: %v", err)
	}
	if !strings.Contains(bodies[0], `"scopes":[]`) {
		t.Fatalf("expected explicit empty scopes array, got %s", bodies[0])
	}
	if strings.Contains(bodies[1], `"scopes"`) {
		t.Fatalf("expected nil scopes to be omitted, got %s", bodies[1])
	}
	if !strings.Contains(bodies[2], `"legacyFullAccess":true`) {
		t.Fatalf("expected legacyFullAccess true, got %s", bodies[2])
	}

	if _, err := projects.InviteMember(context.Background(), "p1", "a@b.com", ProjectRoleOwner); err == nil {
		t.Fatal("expected InviteMember to reject owner role")
	}
	if _, err := projects.UpdateMemberRole(context.Background(), "p1", "u1", ProjectRoleOwner); err == nil {
		t.Fatal("expected UpdateMemberRole to reject owner role")
	}
	if _, err := projects.ListAuditLogs(context.Background(), "p1", &ListAuditLogsOptions{ActionPrefix: "key."}); err != nil {
		t.Fatalf("ListAuditLogs failed: %v", err)
	}
	if !strings.Contains(lastAuditQuery, "actionPrefix=key.") {
		t.Fatalf("expected actionPrefix query param, got %q", lastAuditQuery)
	}

	if !(AccountSummary{SubscriptionStatus: "past_due"}).IsPastDue() {
		t.Fatal("expected past_due to report IsPastDue=true")
	}
	if !(AccountSummary{SubscriptionStatus: "unpaid"}).IsPastDue() {
		t.Fatal("expected unpaid to report IsPastDue=true")
	}
	if !(AccountSummary{SubscriptionStatus: "incomplete"}).IsPaymentIncomplete() {
		t.Fatal("expected incomplete to report IsPaymentIncomplete=true")
	}
}

func TestBillingProvidersAndProjectPlanOverrides(t *testing.T) {
	clearStatus := http.StatusNoContent
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.Method == http.MethodGet && r.URL.Path == "/billing/providers":
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"items":[{"id":"stripe","name":"Stripe","kind":"card","currency":"usd","supportsRecurring":true,"supportsPortal":true,"supportsPix":false,"planSlugs":["pro"]}]}`))
		case r.Method == http.MethodGet && r.URL.Path == "/usage":
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"projectId":"p1","period":"2026-12","planSlug":"pro","planOverride":true,"requestAlertPercent":80,"storageAlertPercent":90,"limits":{"maxProjects":1,"maxDatabasesPerProject":1,"maxBucketsPerProject":1,"maxStorageBytes":1,"maxMonthlyRequests":1}}`))
		case r.Method == http.MethodGet && r.URL.Path == "/billing/project-plans":
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"items":[{"projectId":"p1","planSlug":"scale","planName":"Scale","grantedBy":"admin","updatedAt":"2026-01-01T00:00:00Z","limits":{"maxProjects":1,"maxDatabasesPerProject":1,"maxBucketsPerProject":1,"maxStorageBytes":1,"maxMonthlyRequests":1}}]}`))
		case r.Method == http.MethodGet && r.URL.Path == "/billing/project-plans/p1":
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"projectId":"p1","planSlug":"scale","planName":"Scale","grantedBy":"admin","updatedAt":"2026-01-01T00:00:00Z","limits":{"maxProjects":1,"maxDatabasesPerProject":1,"maxBucketsPerProject":1,"maxStorageBytes":1,"maxMonthlyRequests":1}}`))
		case r.Method == http.MethodPut && r.URL.Path == "/billing/project-plans/p1":
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"projectId":"p1","planSlug":"scale","planName":"Scale","grantedBy":"admin","updatedAt":"2026-01-01T00:00:00Z","note":"beta","limits":{"maxProjects":1,"maxDatabasesPerProject":1,"maxBucketsPerProject":1,"maxStorageBytes":1,"maxMonthlyRequests":1}}`))
		case r.Method == http.MethodDelete && r.URL.Path == "/billing/project-plans/p1":
			w.WriteHeader(clearStatus)
		default:
			t.Errorf("unexpected request %s %s", r.Method, r.URL.Path)
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	defer server.Close()

	client, err := NewClient(ClientOptions{URL: server.URL, APIKey: "ts_key_test"})
	if err != nil {
		t.Fatal(err)
	}
	billing := client.Billing()

	providers, err := billing.ListProviders(context.Background())
	if err != nil || len(providers) != 1 || providers[0].ID != "stripe" {
		t.Fatalf("unexpected ListProviders: %+v err=%v", providers, err)
	}
	usage, err := billing.UsageForCurrentProject(context.Background())
	if err != nil || !usage.PlanOverride || usage.RequestAlertPercent == nil || *usage.RequestAlertPercent != 80 {
		t.Fatalf("unexpected UsageForCurrentProject: %+v err=%v", usage, err)
	}
	overrides, err := billing.ListProjectPlanOverrides(context.Background())
	if err != nil || len(overrides) != 1 || overrides[0].PlanSlug != "scale" {
		t.Fatalf("unexpected ListProjectPlanOverrides: %+v err=%v", overrides, err)
	}
	override, err := billing.GetProjectPlanOverride(context.Background(), "p1")
	if err != nil || override.ProjectID != "p1" {
		t.Fatalf("unexpected GetProjectPlanOverride: %+v err=%v", override, err)
	}
	setResp, err := billing.SetProjectPlanOverride(context.Background(), "p1", SetProjectPlanRequest{PlanSlug: "scale", Note: "beta"})
	if err != nil || setResp.Note != "beta" {
		t.Fatalf("unexpected SetProjectPlanOverride: %+v err=%v", setResp, err)
	}
	if err := billing.ClearProjectPlanOverride(context.Background(), "p1"); err != nil {
		t.Fatalf("ClearProjectPlanOverride 204 failed: %v", err)
	}
	clearStatus = http.StatusOK
	if err := billing.ClearProjectPlanOverride(context.Background(), "p1"); err == nil {
		t.Fatal("expected error when ClearProjectPlanOverride receives 200 instead of 204")
	}
}

func TestFilesMetadataValidationSHA256AndProgress(t *testing.T) {
	payload := []byte("hello world from terrascale")
	goodSum := sha256.Sum256(payload)
	goodHex := hex.EncodeToString(goodSum[:])
	badHex := strings.Repeat("0", 64)

	var servedSHA atomic.Value
	servedSHA.Store(goodHex)
	var serveEmpty atomic.Bool

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.Method {
		case http.MethodHead:
			w.Header().Set("Content-Type", "text/plain")
			w.Header().Set("Content-Disposition", `attachment; filename="report.txt"`)
			w.Header().Set("X-TerraScale-Sha256", goodHex)
			w.WriteHeader(http.StatusOK)
		case http.MethodPut:
			_, _ = io.ReadAll(r.Body)
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"id":"o1","bucketId":"b1","key":"file.txt","contentType":"text/plain","sizeBytes":27,"sha256":"` + goodHex + `","updatedAt":"2026-01-01T00:00:00Z"}`))
		case http.MethodGet:
			w.Header().Set("Content-Type", "text/plain")
			w.Header().Set("Content-Disposition", `attachment; filename*=UTF-8''hello%20report.txt`)
			w.Header().Set("X-TerraScale-Sha256", servedSHA.Load().(string))
			if r.Header.Get("Range") != "" {
				w.Header().Set("Content-Range", "bytes 0-4/27")
				w.WriteHeader(http.StatusPartialContent)
				_, _ = w.Write(payload[:5])
				return
			}
			if serveEmpty.Load() {
				w.Header().Set("Content-Length", "0")
				w.WriteHeader(http.StatusOK)
				return
			}
			w.WriteHeader(http.StatusOK)
			_, _ = w.Write(payload)
		default:
			w.WriteHeader(http.StatusMethodNotAllowed)
		}
	}))
	defer server.Close()

	client, err := NewClient(ClientOptions{URL: server.URL, APIKey: "ts_key_test"})
	if err != nil {
		t.Fatal(err)
	}
	if !client.Files("").ProjectInferred() || client.Files("p1").ProjectInferred() {
		t.Fatal("unexpected ProjectInferred result")
	}
	files := client.Files("p1")

	meta, err := files.HeadObject(context.Background(), "b1", "file.txt", nil)
	if err != nil || meta.ContentDisposition != `attachment; filename="report.txt"` {
		t.Fatalf("unexpected HeadObject meta=%+v err=%v", meta, err)
	}

	if _, err := files.PutObjectBytes(context.Background(), "b1", "file.txt", payload, &PutObjectOptions{ContentType: "not a valid/type;"}); err == nil {
		t.Fatal("expected invalid ContentType validation error")
	}

	var upEvents [][2]int64
	if _, err := files.PutObjectBytes(context.Background(), "b1", "file.txt", payload, &PutObjectOptions{
		ContentType: "text/plain",
		OnProgress:  func(transferred, total int64) { upEvents = append(upEvents, [2]int64{transferred, total}) },
	}); err != nil {
		t.Fatalf("PutObjectBytes failed: %v", err)
	}
	if len(upEvents) == 0 || upEvents[len(upEvents)-1] != [2]int64{int64(len(payload)), int64(len(payload))} {
		t.Fatalf("unexpected upload progress events: %v", upEvents)
	}

	for _, br := range []*ByteRange{RangeFrom(-1), RangeSuffix(-1), RangeBetween(10, 5)} {
		if _, err := files.GetObject(context.Background(), "b1", "file.txt", &GetObjectOptions{Range: br}); err == nil {
			t.Fatalf("expected validation error for ByteRange %+v", br)
		}
	}

	var downEvents [][2]int64
	obj, err := files.GetObject(context.Background(), "b1", "file.txt", &GetObjectOptions{
		VerifySHA256: true,
		OnProgress:   func(transferred, total int64) { downEvents = append(downEvents, [2]int64{transferred, total}) },
	})
	if err != nil {
		t.Fatalf("GetObject failed: %v", err)
	}
	if obj.FileName != "hello report.txt" {
		t.Fatalf("unexpected FileName: %q", obj.FileName)
	}
	got, err := obj.Bytes()
	if err != nil || !bytes.Equal(got, payload) {
		t.Fatalf("unexpected downloaded bytes/err: %q %v", got, err)
	}
	if len(downEvents) == 0 || downEvents[len(downEvents)-1][0] != int64(len(payload)) {
		t.Fatalf("unexpected download progress events: %v", downEvents)
	}

	servedSHA.Store(badHex)
	badObj, err := files.GetObject(context.Background(), "b1", "file.txt", &GetObjectOptions{VerifySHA256: true})
	if err != nil {
		t.Fatalf("GetObject headers failed: %v", err)
	}
	_, err = badObj.Bytes()
	if ErrorCode(err) != CodeChecksumMismatch {
		t.Fatalf("expected %s, got %v", CodeChecksumMismatch, err)
	}

	partialObj, err := files.GetObject(context.Background(), "b1", "file.txt", &GetObjectOptions{Range: RangeBetween(0, 4), VerifySHA256: true})
	if err != nil {
		t.Fatalf("partial GetObject failed: %v", err)
	}
	partialData, err := partialObj.Bytes()
	if err != nil || string(partialData) != "hello" {
		t.Fatalf("partial download should skip full-object SHA-256 verification: %q %v", partialData, err)
	}

	serveEmpty.Store(true)
	emptyObj, err := files.GetObject(context.Background(), "b1", "file.txt", &GetObjectOptions{VerifySHA256: true})
	if err == nil {
		_, err = emptyObj.Bytes()
	}
	if ErrorCode(err) != CodeChecksumMismatch {
		t.Fatalf("expected empty mismatch %s, got %v", CodeChecksumMismatch, err)
	}
}

func TestWebhookSignatureEventsAndRedaction(t *testing.T) {
	payload := []byte(`{"id":"evt_1","type":"document.created"}`)
	ts := int64(1700000000)
	sig := SignWebhookSignature("whsec_test", ts, payload)
	verified, err := VerifyWebhookSignature("whsec_test", sig, payload, &VerifyWebhookOptions{Now: time.Unix(ts+10, 0)})
	if err != nil || verified.Timestamp != ts || verified.SignatureIndex != 0 {
		t.Fatalf("VerifyWebhookSignature failed: %+v err=%v", verified, err)
	}
	neg := -1.0
	if _, err := VerifyWebhookSignature("whsec_test", sig, payload, &VerifyWebhookOptions{ToleranceSeconds: &neg}); err == nil {
		t.Fatal("expected negative ToleranceSeconds error")
	}

	zero := 0
	client, err := NewClient(ClientOptions{URL: "https://example.invalid", APIKey: "ts_key_test"})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := client.Webhooks("p1").ListDeliveries(context.Background(), "w1", &ListDeliveriesOptions{Limit: &zero}); err == nil {
		t.Fatal("expected validation error for Limit <= 0")
	}
	if len(DatabaseScopedWebhookEvents()) != 10 {
		t.Fatalf("expected 10 database scoped webhook events, got %d", len(DatabaseScopedWebhookEvents()))
	}

	samples := []struct {
		name   string
		val    slog.LogValuer
		secret string
	}{
		{"CreatedApiKeyResponse", CreatedApiKeyResponse{Secret: "sec_key_1"}, "sec_key_1"},
		{"CreatedWebhookResponse", CreatedWebhookResponse{Secret: "sec_wh_1"}, "sec_wh_1"},
		{"RotatedWebhookSecretResponse", RotatedWebhookSecretResponse{Secret: "sec_rot_1"}, "sec_rot_1"},
		{"CreatedProjectInviteResponse", CreatedProjectInviteResponse{Token: "sec_inv_1", AcceptURL: "https://x/accept?t=sec_inv_1"}, "sec_inv_1"},
		{"TenantTokenResponse", TenantTokenResponse{Token: "ts_tt_secret_1"}, "ts_tt_secret_1"},
	}
	for _, s := range samples {
		formatted := fmt.Sprintf("%+v", s.val)
		if strings.Contains(formatted, s.secret) || !strings.Contains(formatted, "[redacted]") {
			t.Fatalf("%s Format leaked secret or missed redaction: %s", s.name, formatted)
		}
		logged := s.val.LogValue().String()
		if strings.Contains(logged, s.secret) || !strings.Contains(logged, "[redacted]") {
			t.Fatalf("%s LogValue leaked secret or missed redaction: %s", s.name, logged)
		}
	}

	var analytics ProjectAnalytics
	if err := json.Unmarshal([]byte(`{"projectId":"p1","range":"1h","totals":{"requests":1,"status2xx":1,"status4xx":0,"status5xx":0,"errorRate":0,"bytesIn":1,"bytesOut":1,"clientClosed":2,"latencyMs":{"p50":1,"p95":2,"p99":3,"avg":1.5,"maxMs":9,"samples":10}},"series":[],"endpoints":[],"storage":{"hotDbBytes":0,"coldDbBytes":0,"blobBytes":0,"totalBytes":0},"coverage":{"complete":false,"nodes":[{"node":"n1","region":"gru"}],"missing":[{"node":"n2","region":"fra","since":"2026-01-01T00:00:00Z","reason":"down"}]}}`), &analytics); err != nil {
		t.Fatalf("ProjectAnalytics unmarshal failed: %v", err)
	}
	if analytics.Coverage == nil || analytics.Coverage.Complete || analytics.Totals.LatencyMs.MaxMs == nil || *analytics.Totals.LatencyMs.MaxMs != 9 {
		t.Fatalf("unexpected ProjectAnalytics coverage/latency: %+v", analytics)
	}

	var discovery DiscoveryResponse
	if err := json.Unmarshal([]byte(`{"service":"terrascale","region":"gru","node":"n1","publicUrl":"https://api.example","regions":[{"region":"fra","name":"Frankfurt","url":"https://fra.example","status":"healthy","replication":{"p50Ms":12,"p95Ms":20,"lastMs":15,"samples":5,"windowSeconds":60,"transport":{"roundTripP50Ms":100,"roundTripP95Ms":120,"samples":5,"windowSeconds":60}}}],"endpoints":{"auth":"","oAuth":"","oidcConfiguration":"","jwks":"","projects":"","billing":"","discovery":"","regions":"","docs":"","openApi":""},"capabilities":{"tiering":{"enabled":true,"coldStore":"s3"},"backups":{"enabled":true,"storage":"s3","scheduled":true,"maxPerDatabase":1,"maxBytes":1},"realtime":{"enabled":true,"transport":"sse","eventIdFormat":"id","maxPerProject":1,"maxPerCaller":1},"webhooks":{"enabled":true,"maxPerProject":1,"maxAttempts":1,"events":[]},"analytics":{"enabled":true,"flushIntervalSeconds":1,"minuteRetentionHours":1,"hourRetentionDays":1},"billing":{"enabled":true,"provider":"stripe","providers":["stripe"]},"oAuth":{"enabled":true,"issuer":"","socialProviders":[]},"limits":{"maxObjectBytes":1,"maxRequestBodyBytes":1,"authRateLimitPerMinute":1},"keys":{"tenantLimits":true}}}`), &discovery); err != nil {
		t.Fatalf("DiscoveryResponse unmarshal failed: %v", err)
	}
	if discovery.Capabilities.Keys == nil || !discovery.Capabilities.Keys.TenantLimits || discovery.Regions[0].Replication == nil || discovery.Regions[0].Replication.Transport == nil {
		t.Fatalf("unexpected DiscoveryResponse: %+v", discovery)
	}
}
