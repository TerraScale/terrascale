package terrascale

import (
	"archive/tar"
	"bytes"
	"compress/gzip"
	"context"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"io"
	"math/rand"
	"mime"
	"mime/multipart"
	"net/http"
	"net/http/httptest"
	"os/exec"
	"strings"
	"testing"
	"time"
)

func newTestPlatformClient(t *testing.T, handler http.HandlerFunc) *Client {
	t.Helper()
	srv := httptest.NewServer(handler)
	t.Cleanup(srv.Close)
	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "ts_test_key"})
	if err != nil {
		t.Fatalf("NewClient failed: %v", err)
	}
	return client
}

func sha256Hex(s string) string {
	sum := sha256.Sum256([]byte(s))
	return hex.EncodeToString(sum[:])
}

func TestDeployAppRequestCompressed(t *testing.T) {
	smallWasm := append([]byte{0x00, 'a', 's', 'm'}, bytes.Repeat([]byte{'A'}, AppCompressThresholdBytes-4)...)
	if got := (DeployAppRequest{Component: smallWasm}).Compressed(); !bytes.Equal(got.Component, smallWasm) {
		t.Fatalf("expected component at threshold to remain uncompressed")
	}

	nonWasm := bytes.Repeat([]byte{'B'}, AppCompressThresholdBytes+100)
	if got := (DeployAppRequest{Component: nonWasm}).Compressed(); !bytes.Equal(got.Component, nonWasm) {
		t.Fatalf("expected non-wasm component to remain uncompressed")
	}

	largeWasm := append([]byte{0x00, 'a', 's', 'm'}, bytes.Repeat([]byte{'C'}, AppCompressThresholdBytes+5000)...)
	compressed := (DeployAppRequest{Component: largeWasm}).Compressed()
	if len(compressed.Component) >= len(largeWasm) {
		t.Fatalf("expected compressed size %d < raw size %d", len(compressed.Component), len(largeWasm))
	}
	if compressed.Component[0] != 0x1f || compressed.Component[1] != 0x8b {
		t.Fatalf("expected gzip magic bytes, got %x", compressed.Component[:2])
	}
	zr, err := gzip.NewReader(bytes.NewReader(compressed.Component))
	if err != nil {
		t.Fatalf("gzip.NewReader failed: %v", err)
	}
	defer zr.Close()
	decoded, err := io.ReadAll(zr)
	if err != nil {
		t.Fatalf("read gzip failed: %v", err)
	}
	if !bytes.Equal(decoded, largeWasm) {
		t.Fatalf("decompressed payload mismatch")
	}

	hugeWasm := append([]byte{0x00, 'a', 's', 'm'}, bytes.Repeat([]byte{'D'}, 2*MaxAppPackageBytes+100)...)
	hugeCompressed := (DeployAppRequest{Component: hugeWasm}).Compressed()
	if len(hugeCompressed.Component) >= len(hugeWasm) || hugeCompressed.Component[0] != 0x1f {
		t.Fatalf("expected >2 MiB wasm to be gzipped")
	}

	tooBig := append([]byte{0x00, 'a', 's', 'm'}, bytes.Repeat([]byte{'E'}, MaxAppComponentBytes)...)
	if got := (DeployAppRequest{Component: tooBig}).Compressed(); len(got.Component) != len(tooBig) {
		t.Fatalf("expected >4 MiB wasm to remain untouched")
	}

	rng := rand.New(rand.NewSource(42))
	incompressible := make([]byte, AppCompressThresholdBytes+2048)
	copy(incompressible, []byte{0x00, 'a', 's', 'm'})
	rng.Read(incompressible[4:])
	if got := (DeployAppRequest{Component: incompressible}).Compressed(); !bytes.Equal(got.Component, incompressible) {
		t.Fatalf("expected incompressible wasm to remain raw")
	}
}

func TestAppsClientEndpoints(t *testing.T) {
	var seen []string
	var lastIdem string
	var lastDeployBody DeployAppRequest

	client := newTestPlatformClient(t, func(w http.ResponseWriter, r *http.Request) {
		seen = append(seen, r.Method+" "+r.URL.Path)
		lastIdem = r.Header.Get("Idempotency-Key")
		w.Header().Set("Content-Type", "application/json")
		switch r.Method + " " + r.URL.Path {
		case "GET /projects/p1/apps":
			_, _ = w.Write([]byte(`{"items":[{"projectId":"p1","name":"web","url":"https://web.example","version":"v1","updatedAt":"2026-01-01T00:00:00Z","releases":[]}]}`))
		case "GET /projects/p1/apps/web":
			_, _ = w.Write([]byte(`{"projectId":"p1","name":"web","url":"https://web.example","version":"v1","updatedAt":"2026-01-01T00:00:00Z","releases":[{"version":"v1","createdAt":"2026-01-01T00:00:00Z","bytes":123}]}`))
		case "POST /projects/p1/apps/web/deploy":
			_ = json.NewDecoder(r.Body).Decode(&lastDeployBody)
			_, _ = w.Write([]byte(`{"projectId":"p1","name":"web","url":"https://web.example","version":"v2","updatedAt":"2026-01-01T00:00:00Z","releases":[]}`))
		case "POST /projects/p1/apps/web/rollback":
			_, _ = w.Write([]byte(`{"projectId":"p1","name":"web","url":"https://web.example","version":"v1","updatedAt":"2026-01-01T00:00:00Z","releases":[]}`))
		case "POST /projects/p1/apps/web/invoke":
			_, _ = w.Write([]byte(`{"status":200,"body":"ok","format":"text","version":"v1"}`))
		case "DELETE /projects/p1/apps/web":
			_, _ = w.Write([]byte(`{"id":"web","deleted":true}`))
		case "GET /projects/p1/app-domains", "POST /projects/p1/app-domains", "POST /projects/p1/app-domains/d1/verify", "DELETE /projects/p1/app-domains/d1":
			_, _ = w.Write([]byte(`{"ok":true}`))
		case "GET /projects/p1/containers", "POST /projects/p1/containers/api/deploy", "GET /projects/p1/containers/api", "POST /projects/p1/containers/api/rollback", "GET /projects/p1/containers/usage":
			_, _ = w.Write([]byte(`{"ok":true}`))
		default:
			w.WriteHeader(http.StatusNotFound)
			_, _ = w.Write([]byte(`{"code":"not_found","message":"unexpected"}`))
		}
	})

	ctx := context.Background()
	apps := client.Apps()

	list, err := apps.List(ctx, "p1")
	if err != nil || len(list.Items) != 1 || list.Items[0].Name != "web" {
		t.Fatalf("List failed: %+v err=%v", list, err)
	}
	if _, err := apps.Get(ctx, "p1", "web"); err != nil {
		t.Fatalf("Get failed: %v", err)
	}

	rawWasm := append([]byte{0x00, 'a', 's', 'm'}, bytes.Repeat([]byte{'Z'}, AppCompressThresholdBytes+1000)...)
	if _, err := apps.Deploy(ctx, "p1", "web", DeployAppRequest{Component: rawWasm, ExpectedVersion: "v1"}); err != nil {
		t.Fatalf("Deploy failed: %v", err)
	}
	if len(lastDeployBody.Component) >= len(rawWasm) || lastDeployBody.Component[0] != 0x1f {
		t.Fatalf("expected Deploy to send gzip-compressed wasm")
	}

	if _, err := apps.Rollback(ctx, "p1", "web", RollbackAppRequest{Version: "v1", ExpectedVersion: "v2"}); err != nil {
		t.Fatalf("Rollback failed: %v", err)
	}
	inv, err := apps.Invoke(ctx, "p1", "web", InvokeAppRequest{Path: "/hello", Body: ""})
	if err != nil || inv.Status != 200 || inv.Body != "ok" {
		t.Fatalf("Invoke failed: %+v err=%v", inv, err)
	}
	if _, err := apps.Delete(ctx, "p1", "web"); err != nil {
		t.Fatalf("Delete failed: %v", err)
	}

	if _, err := apps.ListDomains(ctx, "p1"); err != nil {
		t.Fatalf("ListDomains failed: %v", err)
	}
	if _, err := apps.CreateDomain(ctx, "p1", "", "/", "web"); err == nil {
		t.Fatalf("expected CreateDomain validation error for empty host")
	}
	if _, err := apps.CreateDomain(ctx, "p1", "app.example.com", "/", "web"); err != nil {
		t.Fatalf("CreateDomain failed: %v", err)
	}
	if _, err := apps.VerifyDomain(ctx, "p1", "d1"); err != nil {
		t.Fatalf("VerifyDomain failed: %v", err)
	}
	if _, err := apps.DeleteDomain(ctx, "p1", "d1"); err != nil {
		t.Fatalf("DeleteDomain failed: %v", err)
	}

	if _, err := apps.ListContainers(ctx, "p1"); err != nil {
		t.Fatalf("ListContainers failed: %v", err)
	}
	if _, err := apps.DeployContainer(ctx, "p1", "api", "   ", 1); err == nil {
		t.Fatalf("expected DeployContainer validation error for blank image")
	}
	if _, err := apps.DeployContainer(ctx, "p1", "api", "ghcr.io/org/api:v2", 3); err != nil {
		t.Fatalf("DeployContainer failed: %v", err)
	}
	wantDeployKey := sha256Hex("deploy/p1/api/3/ghcr.io/org/api:v2")
	if lastIdem != wantDeployKey {
		t.Fatalf("DeployContainer Idempotency-Key = %q, want %q", lastIdem, wantDeployKey)
	}

	if _, err := apps.GetContainer(ctx, "p1", "api"); err != nil {
		t.Fatalf("GetContainer failed: %v", err)
	}

	if _, err := apps.RollbackContainer(ctx, "p1", "api", 4, nil); err != nil {
		t.Fatalf("RollbackContainer nil failed: %v", err)
	}
	wantRollbackNilKey := sha256Hex("rollback/p1/api/4/")
	if lastIdem != wantRollbackNilKey {
		t.Fatalf("RollbackContainer nil Idempotency-Key = %q, want %q", lastIdem, wantRollbackNilKey)
	}

	toVer := int64(2)
	if _, err := apps.RollbackContainer(ctx, "p1", "api", 4, &toVer); err != nil {
		t.Fatalf("RollbackContainer toVersion failed: %v", err)
	}
	wantRollbackKey := sha256Hex("rollback/p1/api/4/2")
	if lastIdem != wantRollbackKey {
		t.Fatalf("RollbackContainer Idempotency-Key = %q, want %q", lastIdem, wantRollbackKey)
	}

	if _, err := apps.GetContainerUsage(ctx, "p1"); err != nil {
		t.Fatalf("GetContainerUsage failed: %v", err)
	}

	if len(seen) != 16 {
		t.Fatalf("expected 16 HTTP calls, got %d: %v", len(seen), seen)
	}
}

func TestFunctionsClientAndOps(t *testing.T) {
	var capturedQuery map[string]string
	var capturedTestBody map[string]any
	var uploadedParts map[string][]byte
	var uploadedRoles map[string]string
	var uploadedTypes map[string]string
	var uploadedFiles map[string]string

	fnSummary := `{"name":"hello","language":"javascript","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","handlers":[],"production":{},"health":"healthy","invocations24h":10,"errors24h":0}`
	fnDetail := `{"name":"hello","language":"javascript","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","handlers":[],"production":{},"health":"healthy","invocations24h":10,"errors24h":0,"grants":[],"environments":[],"issues":{"open":0}}`
	envState := `{"environment":"production","handlers":[],"triggersPaused":false}`
	verDetail := `{"id":"v1","number":1,"state":"ready","createdAt":"2026-01-01T00:00:00Z","createdBy":{"kind":"user","id":"u1","label":"U"},"language":"javascript","sizeBytes":10,"origin":"cli","hasSources":true,"activeIn":[],"candidateIn":[],"diagnostics":[],"manifest":{},"parts":[],"build":{"origin":"cli","toolchain":{},"inputDigest":"a","outputDigest":"b","builtAt":"2026-01-01T00:00:00Z"}}`
	invDetail := `{"id":"i1","function":"hello","handler":"run","version":{"id":"v1","number":1},"environment":"production","trigger":"http","attempt":1,"status":"ok","startedAt":"2026-01-01T00:00:00Z","wallMs":5,"cpuMs":2,"peakMemoryBytes":1024,"hostCalls":1,"event":{},"truncated":false,"logs":[],"timeline":[],"usage":{"readUnits":1,"writeUnits":0,"egressBytes":0}}`
	envInfo := `{"name":"staging","createdAt":"2026-01-01T00:00:00Z","settings":{"databases":{"main":"db_staging"}},"functions":0,"secrets":0}`
	secretInfo := `{"name":"API_TOKEN","environment":"staging","updatedAt":"2026-01-01T00:00:00Z","updatedBy":"u1","usedBy":["hello"]}`

	client := newTestPlatformClient(t, func(w http.ResponseWriter, r *http.Request) {
		capturedQuery = make(map[string]string)
		for k, v := range r.URL.Query() {
			if len(v) > 0 {
				capturedQuery[k] = v[0]
			}
		}
		w.Header().Set("Content-Type", "application/json")
		key := r.Method + " " + r.URL.Path
		switch key {
		case "GET /projects/p1/functions":
			_, _ = w.Write([]byte(`{"items":[` + fnSummary + `]}`))
		case "POST /projects/p1/functions", "GET /projects/p1/functions/hello", "PATCH /projects/p1/functions/hello", "POST /projects/p1/functions/hello/restore":
			_, _ = w.Write([]byte(fnDetail))
		case "DELETE /projects/p1/functions/hello":
			_, _ = w.Write([]byte(fnSummary))
		case "GET /projects/p1/functions/hello/versions":
			_, _ = w.Write([]byte(`{"items":[{"id":"v1","number":1,"state":"ready","createdAt":"2026-01-01T00:00:00Z","createdBy":{"kind":"user","id":"u1","label":"U"},"language":"javascript","sizeBytes":10,"origin":"cli","hasSources":true,"activeIn":[],"candidateIn":[]}]}`))
		case "POST /projects/p1/functions/hello/versions":
			uploadedParts = make(map[string][]byte)
			uploadedRoles = make(map[string]string)
			uploadedTypes = make(map[string]string)
			uploadedFiles = make(map[string]string)
			mediaType, params, err := mime.ParseMediaType(r.Header.Get("Content-Type"))
			if err != nil || mediaType != "multipart/form-data" {
				t.Errorf("expected multipart/form-data, got %q err=%v", r.Header.Get("Content-Type"), err)
			}
			mr := multipart.NewReader(r.Body, params["boundary"])
			for {
				part, err := mr.NextPart()
				if err == io.EOF {
					break
				}
				if err != nil {
					t.Errorf("NextPart failed: %v", err)
					break
				}
				data, _ := io.ReadAll(part)
				name := part.FormName()
				uploadedParts[name] = data
				uploadedRoles[name] = part.Header.Get("X-TerraScale-Role")
				uploadedTypes[name] = part.Header.Get("Content-Type")
				uploadedFiles[name] = part.FileName()
			}
			_, _ = w.Write([]byte(verDetail))
		case "GET /projects/p1/functions/hello/versions/ver1":
			_, _ = w.Write([]byte(verDetail))
		case "GET /projects/p1/functions/hello/versions/ver1/source":
			_, _ = w.Write([]byte(`{"files":[{"path":"index.js","text":"export default 1;"}]}`))
		case "GET /projects/p1/functions/hello/environments/production", "POST /projects/p1/functions/hello/environments/production/activate", "PATCH /projects/p1/functions/hello/environments/production":
			_, _ = w.Write([]byte(envState))
		case "POST /projects/p1/functions/hello/handlers/run/test":
			capturedTestBody = nil
			_ = json.NewDecoder(r.Body).Decode(&capturedTestBody)
			_, _ = w.Write([]byte(`{"invocation":` + invDetail + `,"rolledBack":true}`))
		case "GET /projects/p1/functions/hello/invocations":
			_, _ = w.Write([]byte(`{"items":[]}`))
		case "GET /projects/p1/functions/hello/invocations/i1":
			_, _ = w.Write([]byte(invDetail))
		case "GET /projects/p1/functions/hello/metrics":
			_, _ = w.Write([]byte(`{"range":"24h","bucketMs":60000,"series":{"invocations":[],"errors":[],"p50Ms":[],"p95Ms":[],"cpuMs":[]},"totals":{"invocations":0,"errors":0,"p95Ms":0,"deadLetters":0},"breakdown":{"version":[],"handler":[],"trigger":[]}}`))
		case "GET /projects/p1/functions/hello/issues":
			_, _ = w.Write([]byte(`{"items":[]}`))
		case "GET /projects/p1/function-environments":
			_, _ = w.Write([]byte(`{"items":[` + envInfo + `]}`))
		case "POST /projects/p1/function-environments", "PATCH /projects/p1/function-environments/staging":
			_, _ = w.Write([]byte(envInfo))
		case "DELETE /projects/p1/function-environments/staging":
			_, _ = w.Write([]byte(`{"name":"staging","deleted":true}`))
		case "GET /projects/p1/function-secrets":
			_, _ = w.Write([]byte(`{"items":[` + secretInfo + `]}`))
		case "PUT /projects/p1/function-secrets/staging/API_TOKEN":
			_, _ = w.Write([]byte(secretInfo))
		case "DELETE /projects/p1/function-secrets/staging/API_TOKEN":
			_, _ = w.Write([]byte(`{"name":"API_TOKEN","environment":"staging","deleted":true}`))
		default:
			w.WriteHeader(http.StatusNotFound)
			_, _ = w.Write([]byte(`{"code":"not_found","message":"` + key + `"}`))
		}
	})

	ctx := context.Background()
	fns := client.Functions()

	if _, err := fns.List(ctx, "p1", &FunctionListOptions{Limit: 201}); err == nil {
		t.Fatalf("expected limit > 200 error")
	}
	if _, err := fns.List(ctx, "p1", &FunctionListOptions{Limit: -1}); err == nil {
		t.Fatalf("expected limit < 1 error")
	}
	if _, err := fns.List(ctx, "p1", &FunctionListOptions{
		Health:         FunctionHealthHealthy,
		Trigger:        FunctionTriggerHTTP,
		Query:          "hel",
		Database:       "main",
		IncludeDeleted: true,
		Cursor:         "c1",
	}); err != nil {
		t.Fatalf("List failed: %v", err)
	}
	if capturedQuery["health"] != "healthy" || capturedQuery["trigger"] != "http" || capturedQuery["q"] != "hel" || capturedQuery["database"] != "main" || capturedQuery["includeDeleted"] != "true" || capturedQuery["cursor"] != "c1" || capturedQuery["limit"] != "50" {
		t.Fatalf("unexpected List query: %+v", capturedQuery)
	}

	if _, err := fns.Create(ctx, "p1", CreateFunctionRequest{Name: "hello", Language: FunctionLangJavaScript}); err != nil {
		t.Fatalf("Create failed: %v", err)
	}
	if _, err := fns.Get(ctx, "p1", "hello"); err != nil {
		t.Fatalf("Get failed: %v", err)
	}
	desc := "updated"
	if _, err := fns.Update(ctx, "p1", "hello", UpdateFunctionRequest{Description: &desc}); err != nil {
		t.Fatalf("Update failed: %v", err)
	}
	if _, err := fns.Delete(ctx, "p1", "hello"); err != nil {
		t.Fatalf("Delete failed: %v", err)
	}
	if _, err := fns.Restore(ctx, "p1", "hello"); err != nil {
		t.Fatalf("Restore failed: %v", err)
	}
	if _, err := fns.ListVersions(ctx, "p1", "hello", &PageOptions{Limit: Int(10), Cursor: "v0"}); err != nil {
		t.Fatalf("ListVersions failed: %v", err)
	}
	if capturedQuery["limit"] != "10" || capturedQuery["cursor"] != "v0" {
		t.Fatalf("unexpected ListVersions query: %+v", capturedQuery)
	}

	_, err := fns.UploadVersion(ctx, "p1", "hello", FunctionVersionUpload{
		Manifest: []byte(`{"handlers":[]}`),
		Sources:  []byte{0x28, 0xB5, 0x2F, 0xFD},
		Build: []FunctionUploadPart{
			{Name: "index.js", Role: FunctionPartModule, Bytes: []byte("export default 1;"), MediaType: "text/javascript"},
			{Name: "map.json", Role: FunctionPartLineMap, Bytes: []byte("{}"), MediaType: "application/json"},
		},
		Message: "initial release",
	})
	if err != nil {
		t.Fatalf("UploadVersion failed: %v", err)
	}
	if uploadedFiles["manifest"] != "manifest.json" || uploadedTypes["manifest"] != "application/json" {
		t.Fatalf("unexpected manifest headers: file=%q type=%q", uploadedFiles["manifest"], uploadedTypes["manifest"])
	}
	if uploadedFiles["sources"] != "sources.tar.zst" || uploadedTypes["sources"] != "application/zstd" {
		t.Fatalf("unexpected sources headers: file=%q type=%q", uploadedFiles["sources"], uploadedTypes["sources"])
	}
	if uploadedRoles["build/index.js"] != "module" || uploadedTypes["build/index.js"] != "text/javascript" {
		t.Fatalf("unexpected build/index.js headers: role=%q type=%q", uploadedRoles["build/index.js"], uploadedTypes["build/index.js"])
	}
	if uploadedRoles["build/map.json"] != "linemap" || string(uploadedParts["message"]) != "initial release" {
		t.Fatalf("unexpected build/map.json or message part: role=%q msg=%q", uploadedRoles["build/map.json"], string(uploadedParts["message"]))
	}

	if _, err := fns.GetVersion(ctx, "p1", "hello", "ver1"); err != nil {
		t.Fatalf("GetVersion failed: %v", err)
	}
	src, err := fns.GetVersionSource(ctx, "p1", "hello", "ver1")
	if err != nil || len(src.Files) != 1 {
		t.Fatalf("GetVersionSource failed: %+v err=%v", src, err)
	}
	if _, err := fns.GetEnvironment(ctx, "p1", "hello", ""); err != nil {
		t.Fatalf("GetEnvironment failed: %v", err)
	}
	if _, err := fns.ActivateVersion(ctx, "p1", "hello", "", ActivateFunctionVersionRequest{Version: "v1"}); err != nil {
		t.Fatalf("ActivateVersion failed: %v", err)
	}
	if _, err := fns.UpdateEnvironment(ctx, "p1", "hello", "", UpdateFunctionEnvironmentRequest{TriggersPaused: Bool(true)}); err != nil {
		t.Fatalf("UpdateEnvironment failed: %v", err)
	}

	if _, err := fns.TestHandler(ctx, "p1", "hello", "run", TestFunctionRequest{Event: json.RawMessage(`{"x":1}`)}); err != nil {
		t.Fatalf("TestHandler default dryRun failed: %v", err)
	}
	if capturedTestBody["dryRun"] != true {
		t.Fatalf("expected default dryRun=true, got %#v", capturedTestBody["dryRun"])
	}
	if _, err := fns.TestHandler(ctx, "p1", "hello", "run", TestFunctionRequest{Event: json.RawMessage(`{"x":1}`), DryRun: Bool(false)}); err != nil {
		t.Fatalf("TestHandler explicit dryRun=false failed: %v", err)
	}
	if capturedTestBody["dryRun"] != false {
		t.Fatalf("expected dryRun=false, got %#v", capturedTestBody["dryRun"])
	}

	from := time.Date(2026, 1, 2, 3, 4, 5, 0, time.UTC)
	to := from.Add(time.Hour)
	if _, err := fns.ListInvocations(ctx, "p1", "hello", &FunctionInvocationListOptions{
		Status:  FunctionInvocationOK,
		Trigger: FunctionTriggerHTTP,
		Handler: "run",
		Version: Int(2),
		From:    from,
		To:      to,
		Cursor:  "cur",
		Limit:   25,
	}); err != nil {
		t.Fatalf("ListInvocations failed: %v", err)
	}
	if capturedQuery["environment"] != "production" || capturedQuery["status"] != "ok" || capturedQuery["trigger"] != "http" || capturedQuery["handler"] != "run" || capturedQuery["version"] != "2" || capturedQuery["from"] != "2026-01-02T03:04:05Z" || capturedQuery["to"] != "2026-01-02T04:04:05Z" || capturedQuery["cursor"] != "cur" || capturedQuery["limit"] != "25" {
		t.Fatalf("unexpected ListInvocations query: %+v", capturedQuery)
	}

	if _, err := fns.GetInvocation(ctx, "p1", "hello", "i1"); err != nil {
		t.Fatalf("GetInvocation failed: %v", err)
	}
	if _, err := fns.GetMetrics(ctx, "p1", "hello", FunctionMetricsOptions{}); err == nil {
		t.Fatalf("expected error for empty metrics range")
	}
	if _, err := fns.GetMetrics(ctx, "p1", "hello", FunctionMetricsOptions{Range: FunctionMetricsDay, Handler: "run", Version: Int(1)}); err != nil {
		t.Fatalf("GetMetrics failed: %v", err)
	}
	if capturedQuery["range"] != "24h" || capturedQuery["environment"] != "production" || capturedQuery["handler"] != "run" || capturedQuery["version"] != "1" {
		t.Fatalf("unexpected GetMetrics query: %+v", capturedQuery)
	}
	if _, err := fns.ListIssues(ctx, "p1", "hello", nil); err != nil {
		t.Fatalf("ListIssues failed: %v", err)
	}
	if capturedQuery["limit"] != "50" {
		t.Fatalf("unexpected ListIssues limit: %+v", capturedQuery)
	}

	if _, err := fns.ListEnvironments(ctx, "p1"); err != nil {
		t.Fatalf("ListEnvironments failed: %v", err)
	}
	if _, err := fns.CreateEnvironment(ctx, "p1", CreateFunctionEnvironmentRequest{Name: "staging"}); err != nil {
		t.Fatalf("CreateEnvironment failed: %v", err)
	}
	if _, err := fns.UpdateProjectEnvironment(ctx, "p1", "staging", UpdateFunctionEnvironmentSettingsRequest{
		Settings: FunctionEnvironmentSettings{Databases: map[string]string{"main": "db_staging"}},
	}); err != nil {
		t.Fatalf("UpdateProjectEnvironment failed: %v", err)
	}
	if del, err := fns.DeleteEnvironment(ctx, "p1", "staging"); err != nil || !del.Deleted {
		t.Fatalf("DeleteEnvironment failed: %+v err=%v", del, err)
	}
	if _, err := fns.ListSecrets(ctx, "p1", ""); err != nil {
		t.Fatalf("ListSecrets failed: %v", err)
	}
	if capturedQuery["environment"] != "production" {
		t.Fatalf("expected ListSecrets default environment=production, got %+v", capturedQuery)
	}
	if _, err := fns.SetSecret(ctx, "p1", "staging", "API_TOKEN", PutFunctionSecretRequest{Value: "shh"}); err != nil {
		t.Fatalf("SetSecret failed: %v", err)
	}
	if del, err := fns.DeleteSecret(ctx, "p1", "staging", "API_TOKEN"); err != nil || !del.Deleted || del.Environment != "staging" {
		t.Fatalf("DeleteSecret failed: %+v err=%v", del, err)
	}
}

func TestFunctionSourceArchive(t *testing.T) {
	if err := ValidateFunctionSourcePaths(nil); err == nil {
		t.Fatalf("expected error for empty files")
	}
	tooMany := make([]FunctionSourceEntry, MaxFunctionSourceFiles+1)
	for i := range tooMany {
		tooMany[i] = FunctionSourceEntry{Path: "f.js", Text: ""}
	}
	if err := ValidateFunctionSourcePaths(tooMany); err == nil {
		t.Fatalf("expected error for > MaxFunctionSourceFiles")
	}
	badPaths := []string{
		"",
		strings.Repeat("a", 257),
		"/abs.js",
		"dir\\file.js",
		"dir//file.js",
		"dir/",
		"./file.js",
		"../file.js",
		"a/./b.js",
		"a/../b.js",
		"bad\x00name.js",
		"a:b.js",
		"a*b.js",
		"a?b.js",
		`a"b.js`,
		"a<b>c.js",
		"a|b.js",
	}
	for _, p := range badPaths {
		if err := ValidateFunctionSourcePaths([]FunctionSourceEntry{{Path: p, Text: "x"}}); err == nil {
			t.Fatalf("expected validation error for path %q", p)
		}
	}
	if err := ValidateFunctionSourcePaths([]FunctionSourceEntry{{Path: "a.js", Text: "1"}, {Path: "a.js", Text: "2"}}); err == nil {
		t.Fatalf("expected duplicate path error")
	}

	filesA := []FunctionSourceEntry{
		{Path: "z/util.js", Text: "export const z = 1;"},
		{Path: "a/index.js", Text: "export const a = 2;"},
	}
	filesB := []FunctionSourceEntry{filesA[1], filesA[0]}
	tarA, err := PackFunctionSourceTar(filesA)
	if err != nil {
		t.Fatalf("PackFunctionSourceTar A failed: %v", err)
	}
	tarB, err := PackFunctionSourceTar(filesB)
	if err != nil {
		t.Fatalf("PackFunctionSourceTar B failed: %v", err)
	}
	if !bytes.Equal(tarA, tarB) {
		t.Fatalf("expected deterministic tar output regardless of input order")
	}

	tr := tar.NewReader(bytes.NewReader(tarA))
	var names []string
	for {
		hdr, err := tr.Next()
		if err == io.EOF {
			break
		}
		if err != nil {
			t.Fatalf("tar.Next failed: %v", err)
		}
		if hdr.Mode != 0o644 || hdr.Uid != 0 || hdr.Gid != 0 || !hdr.ModTime.Equal(time.Unix(0, 0).UTC()) {
			t.Fatalf("unexpected tar metadata for %s: %+v", hdr.Name, hdr)
		}
		names = append(names, hdr.Name)
	}
	if strings.Join(names, ",") != "a/index.js,z/util.js" {
		t.Fatalf("unexpected tar order: %v", names)
	}

	bigFiles := []FunctionSourceEntry{
		{Path: "big.js", Text: strings.Repeat("0123456789abcdef", 12000)},
		{Path: "small.js", Text: "export default 42;"},
	}
	bigTar, err := PackFunctionSourceTar(bigFiles)
	if err != nil {
		t.Fatalf("PackFunctionSourceTar big failed: %v", err)
	}
	archive, err := PackFunctionSourceArchive(bigFiles)
	if err != nil {
		t.Fatalf("PackFunctionSourceArchive big failed: %v", err)
	}
	if len(archive) < 8 || !bytes.Equal(archive[:4], []byte{0x28, 0xB5, 0x2F, 0xFD}) {
		t.Fatalf("invalid zstd magic")
	}
	if archive[4] != 0xA0 {
		t.Fatalf("expected single-segment 4-byte FCS descriptor 0xA0, got 0x%02x", archive[4])
	}
	if gotSize := binary.LittleEndian.Uint32(archive[5:9]); int(gotSize) != len(bigTar) {
		t.Fatalf("FCS = %d, want %d", gotSize, len(bigTar))
	}

	offset := 9
	var reassembled []byte
	blocks := 0
	for {
		hdr := uint32(archive[offset]) | uint32(archive[offset+1])<<8 | uint32(archive[offset+2])<<16
		offset += 3
		last := hdr & 1
		blockType := (hdr >> 1) & 3
		blockSize := int(hdr >> 3)
		if blockType != 0 {
			t.Fatalf("expected raw block type 0, got %d", blockType)
		}
		if blockSize > zstdMaxRawBlockBytes {
			t.Fatalf("block size %d exceeds 128 KiB", blockSize)
		}
		reassembled = append(reassembled, archive[offset:offset+blockSize]...)
		offset += blockSize
		blocks++
		if last == 1 {
			break
		}
	}
	if blocks < 2 || offset != len(archive) || !bytes.Equal(reassembled, bigTar) {
		t.Fatalf("multi-block zstd decode mismatch: blocks=%d offset=%d len=%d", blocks, offset, len(archive))
	}

	if zstdBin, err := exec.LookPath("zstd"); err == nil {
		cmd := exec.Command(zstdBin, "-d", "-c")
		cmd.Stdin = bytes.NewReader(archive)
		out, err := cmd.Output()
		if err != nil {
			t.Fatalf("zstd -d failed: %v", err)
		}
		if !bytes.Equal(out, bigTar) {
			t.Fatalf("zstd -d output did not match original tar")
		}
	}

	if _, err := PackFunctionSourceArchiveWithCompressor(filesA, nil); err == nil {
		t.Fatalf("expected error for nil compressor")
	}
	called := false
	custom, err := PackFunctionSourceArchiveWithCompressor(filesA, func(b []byte) ([]byte, error) {
		called = true
		return []byte("custom-zstd"), nil
	})
	if err != nil || !called || string(custom) != "custom-zstd" {
		t.Fatalf("PackFunctionSourceArchiveWithCompressor failed: called=%v out=%q err=%v", called, custom, err)
	}
	if _, err := PackFunctionSourceArchiveWithCompressor(filesA, func(b []byte) ([]byte, error) {
		return make([]byte, MaxFunctionArchiveBytes+1), nil
	}); err == nil {
		t.Fatalf("expected error when compressed archive exceeds 10 MiB")
	}
}

func TestDashboardClientAllEndpoints(t *testing.T) {
	var seen []string
	viewJSON := `{"id":"v1","projectId":"p1","name":"Main","filter":{"environment":"prod"},"createdBy":"u1","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z"}`
	prefJSON := `{"projectId":"p1","pins":[{"database":"db1","pinnedAt":"2026-01-01T00:00:00Z"}],"recents":[{"database":"db1","selectedAt":"2026-01-01T00:00:00Z"}],"filter":{"environment":"prod"}}`

	client := newTestPlatformClient(t, func(w http.ResponseWriter, r *http.Request) {
		seen = append(seen, r.Method+" "+r.URL.Path)
		w.Header().Set("Content-Type", "application/json")
		switch r.Method + " " + r.URL.Path {
		case "GET /projects/p1/dashboard/database-capacity":
			_, _ = w.Write([]byte(`{"used":3,"limit":10}`))
		case "GET /projects/p1/dashboard/views":
			_, _ = w.Write([]byte(`{"items":[` + viewJSON + `],"defaultViewId":"v1"}`))
		case "POST /projects/p1/dashboard/views", "PUT /projects/p1/dashboard/views/v1":
			_, _ = w.Write([]byte(viewJSON))
		case "DELETE /projects/p1/dashboard/views/v1":
			_, _ = w.Write([]byte(`{"id":"v1","deleted":true}`))
		case "PUT /projects/p1/dashboard/default-view":
			_, _ = w.Write([]byte(`{"projectId":"p1","viewId":"v1"}`))
		case "DELETE /projects/p1/dashboard/default-view":
			_, _ = w.Write([]byte(`{"projectId":"p1","viewId":null}`))
		case "GET /projects/p1/dashboard/preferences",
			"PUT /projects/p1/dashboard/preferences/pins/db1",
			"DELETE /projects/p1/dashboard/preferences/pins/db1",
			"POST /projects/p1/dashboard/preferences/recents",
			"DELETE /projects/p1/dashboard/preferences/recents",
			"PUT /projects/p1/dashboard/preferences/filter",
			"DELETE /projects/p1/dashboard/preferences/filter":
			_, _ = w.Write([]byte(prefJSON))
		default:
			w.WriteHeader(http.StatusNotFound)
			_, _ = w.Write([]byte(`{"code":"not_found","message":"unexpected"}`))
		}
	})

	ctx := context.Background()
	dash := client.Projects().Dashboard("p1")
	filter := DirectoryViewFilter{Environment: "prod"}

	capResp, err := dash.GetDatabaseCapacity(ctx)
	if err != nil || capResp.Used == nil || *capResp.Used != 3 || capResp.Limit == nil || *capResp.Limit != 10 {
		t.Fatalf("GetDatabaseCapacity failed: %+v err=%v", capResp, err)
	}
	if _, err := dash.ListViews(ctx); err != nil {
		t.Fatalf("ListViews failed: %v", err)
	}
	if _, err := dash.CreateView(ctx, "Main", &filter); err != nil {
		t.Fatalf("CreateView failed: %v", err)
	}
	if _, err := dash.UpdateView(ctx, "v1", "Main", &filter); err != nil {
		t.Fatalf("UpdateView failed: %v", err)
	}
	if _, err := dash.DeleteView(ctx, "v1"); err != nil {
		t.Fatalf("DeleteView failed: %v", err)
	}
	if _, err := dash.SetDefaultView(ctx, "v1"); err != nil {
		t.Fatalf("SetDefaultView failed: %v", err)
	}
	if _, err := dash.ClearDefaultView(ctx); err != nil {
		t.Fatalf("ClearDefaultView failed: %v", err)
	}
	if _, err := dash.GetPreferences(ctx); err != nil {
		t.Fatalf("GetPreferences failed: %v", err)
	}
	if _, err := dash.PinDatabase(ctx, "db1"); err != nil {
		t.Fatalf("PinDatabase failed: %v", err)
	}
	if _, err := dash.UnpinDatabase(ctx, "db1"); err != nil {
		t.Fatalf("UnpinDatabase failed: %v", err)
	}
	if _, err := dash.AddRecentDatabase(ctx, "db1"); err != nil {
		t.Fatalf("AddRecentDatabase failed: %v", err)
	}
	if _, err := dash.ClearRecentDatabases(ctx); err != nil {
		t.Fatalf("ClearRecentDatabases failed: %v", err)
	}
	if _, err := dash.SetFilter(ctx, filter); err != nil {
		t.Fatalf("SetFilter failed: %v", err)
	}
	if _, err := dash.ClearFilter(ctx); err != nil {
		t.Fatalf("ClearFilter failed: %v", err)
	}

	if len(seen) != 14 {
		t.Fatalf("expected 14 dashboard calls, got %d: %v", len(seen), seen)
	}
}
