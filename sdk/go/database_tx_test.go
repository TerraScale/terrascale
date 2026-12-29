package terrascale

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
)

func newTestClient(t *testing.T, handler http.HandlerFunc) *Client {
	t.Helper()
	srv := httptest.NewServer(handler)
	t.Cleanup(srv.Close)
	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "ts_test_key", MaxAttempts: 3})
	if err != nil {
		t.Fatalf("NewClient failed: %v", err)
	}
	return client
}

func writeTxTestJSON(t *testing.T, w http.ResponseWriter, status int, body string) {
	t.Helper()
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(status)
	_, _ = io.WriteString(w, body)
}

func TestDatabasesClient(t *testing.T) {
	client := newTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.Method == http.MethodGet && r.URL.Path == "/databases":
			writeTxTestJSON(t, w, 200, `{"items":[{"id":"db1","projectId":"p1","name":"app","createdAt":"2026-01-01T00:00:00Z"}],"nextCursor":"c2"}`)
		case r.Method == http.MethodPost && r.URL.Path == "/databases":
			writeTxTestJSON(t, w, 201, `{"id":"db2","projectId":"p1","name":"analytics","createdAt":"2026-01-01T00:00:00Z","regions":["fra"]}`)
		case r.Method == http.MethodGet && r.URL.Path == "/databases/analytics":
			writeTxTestJSON(t, w, 200, `{"id":"db2","projectId":"p1","name":"analytics","createdAt":"2026-01-01T00:00:00Z","collectionCount":2,"tier":"hot","hot":true}`)
		case r.Method == http.MethodDelete && r.URL.Path == "/databases/analytics":
			writeTxTestJSON(t, w, 200, `{"id":"db2","deleted":true}`)
		default:
			t.Errorf("unexpected %s %s", r.Method, r.URL.String())
			w.WriteHeader(404)
		}
	})
	ctx := context.Background()
	dbs := client.Databases()
	list, err := dbs.List(ctx, nil)
	if err != nil || len(list) != 1 || list[0].Name != "app" {
		t.Fatalf("List got (%+v, %v)", list, err)
	}
	page, err := dbs.ListPage(ctx, &PageOptions{Limit: Int(1)})
	if err != nil || len(page.Items) != 1 || page.NextCursor != "c2" {
		t.Fatalf("ListPage got (%+v, %v)", page, err)
	}
	created, err := dbs.Create(ctx, "analytics", CreateDatabaseOptions{Regions: []string{"fra"}})
	if err != nil || created.Name != "analytics" {
		t.Fatalf("Create got (%+v, %v)", created, err)
	}
	details, err := dbs.Get(ctx, "analytics")
	if err != nil || details.CollectionCount != 2 {
		t.Fatalf("Get got (%+v, %v)", details, err)
	}
	del, err := dbs.Delete(ctx, "analytics")
	if err != nil || !del.Deleted {
		t.Fatalf("Delete got (%+v, %v)", del, err)
	}
	if dbs.DB("analytics").Name() != "analytics" {
		t.Fatalf("DB helper mismatch")
	}
}

func TestCreateCollectionsAndFallback(t *testing.T) {
	var mode atomic.Int32
	client := newTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/databases/app/collections/bulk/create" {
			if mode.Load() == 0 {
				var req bulkCreateCollectionsRequest
				if err := json.NewDecoder(r.Body).Decode(&req); err != nil {
					t.Errorf("decode bulk request: %v", err)
				}
				if !req.SkipExisting || len(req.Collections) != 2 || req.Collections[0].Description != "users desc" {
					t.Errorf("unexpected bulk request: %+v", req)
				}
				writeTxTestJSON(t, w, 200, `{"created":[{"name":"users","mode":"Schema","description":"users desc","fields":[],"indexes":[],"relations":[]}],"existing":[{"name":"logs","mode":"Schemaless","fields":[],"indexes":[],"relations":[]}]}`)
				return
			}
			writeTxTestJSON(t, w, 404, `{"code":"not_found","message":"missing"}`)
			return
		}
		if r.Method == http.MethodPost && r.URL.Path == "/databases/app/collections" {
			var req CreateCollectionRequest
			_ = json.NewDecoder(r.Body).Decode(&req)
			if req.Name == "logs" {
				writeTxTestJSON(t, w, 409, `{"code":"collection_exists","message":"exists"}`)
				return
			}
			writeTxTestJSON(t, w, 201, `{"name":"`+req.Name+`","mode":"`+string(req.Mode)+`","fields":[],"indexes":[],"relations":[]}`)
			return
		}
		if r.Method == http.MethodGet && r.URL.Path == "/databases/app/collections/logs" {
			writeTxTestJSON(t, w, 200, `{"name":"logs","mode":"Schemaless","fields":[],"indexes":[],"relations":[]}`)
			return
		}
		w.WriteHeader(404)
	})
	ctx := context.Background()
	db := client.DB("app")
	if _, err := db.CreateCollections(ctx, nil, nil); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected validation error for empty bulk create, got %v", err)
	}
	tooMany := make([]CreateCollectionRequest, MaxBulkCollections+1)
	if _, err := db.CreateCollections(ctx, tooMany, nil); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected validation error for oversized bulk create, got %v", err)
	}
	rel := DefineRelation("authorId", "users")
	if rel.LocalField != "authorId" || rel.TargetCollection != "users" || rel.TargetField != "id" {
		t.Fatalf("DefineRelation mismatch: %+v", rel)
	}
	defs := []CollectionDef{
		DefineCollection("users", ModeSchema).WithDescription("users desc").Relation("author", rel),
		DefineCollection("logs", ModeSchemaless),
	}
	res, err := db.CreateCollectionDefs(ctx, defs, &CreateCollectionsOptions{SkipExisting: true})
	if err != nil || len(res.Created) != 1 || len(res.Existing) != 1 {
		t.Fatalf("CreateCollectionDefs got (%+v, %v)", res, err)
	}
	mode.Store(1)
	res, err = db.CreateCollectionDefs(ctx, defs, &CreateCollectionsOptions{SkipExisting: true, Fallback: true})
	if err != nil || len(res.Created) != 1 || res.Created[0].Name != "users" || len(res.Existing) != 1 || res.Existing[0].Name != "logs" {
		t.Fatalf("fallback got (%+v, %v)", res, err)
	}
}

func TestStreamDocuments(t *testing.T) {
	t.Run("multi-page", func(t *testing.T) {
		client := newTestClient(t, func(w http.ResponseWriter, r *http.Request) {
			if r.Header.Get("Accept") != mediaNdjson {
				t.Errorf("unexpected Accept: %s", r.Header.Get("Accept"))
			}
			w.Header().Set("Content-Type", mediaNdjson)
			if r.URL.Query().Get("cursor") == "" {
				_, _ = io.WriteString(w, "{\"collection\":\"users\",\"id\":\"1\",\"createdAt\":\"t1\",\"updatedAt\":\"t1\",\"data\":{\"name\":\"a\"}}\n{\"collection\":\"users\",\"id\":\"2\",\"createdAt\":\"t1\",\"updatedAt\":\"t1\",\"data\":{\"name\":\"b\"}}\n{\"end\":true,\"documents\":2,\"nextCursor\":\"c2\"}\n")
				return
			}
			_, _ = io.WriteString(w, "{\"collection\":\"posts\",\"id\":\"3\",\"createdAt\":\"t2\",\"updatedAt\":\"t2\",\"data\":{\"title\":\"hi\"}}\n{\"end\":true,\"documents\":1}\n")
		})
		var got []*ExportedDocument
		for doc, err := range client.DB("app").StreamDocuments(context.Background(), &DatabaseExportOptions{PageSize: 2}) {
			if err != nil {
				t.Fatalf("unexpected error: %v", err)
			}
			got = append(got, doc)
		}
		if len(got) != 3 || got[0].ID != "1" || got[2].Collection != "posts" {
			t.Fatalf("unexpected docs: %+v", got)
		}
	})
	cases := []struct {
		name string
		body string
		code string
	}{
		{"sentinel-mismatch", "{\"collection\":\"c\",\"id\":\"1\",\"createdAt\":\"t\",\"updatedAt\":\"t\",\"data\":{}}\n{\"end\":true,\"documents\":2}\n", "incomplete_export"},
		{"cursor-zero-docs", "{\"end\":true,\"documents\":0,\"nextCursor\":\"c1\"}\n", "incomplete_export"},
		{"trailing-line", "{\"end\":true,\"documents\":0}\n{\"end\":true,\"documents\":0}\n", "incomplete_export"},
		{"trailing-bytes", "{\"end\":true,\"documents\":0}", "incomplete_export"},
		{"premature-eof", "{\"collection\":\"c\",\"id\":\"1\",\"createdAt\":\"t\",\"updatedAt\":\"t\",\"data\":{}}\n", "incomplete_export"},
		{"invalid-utf8", "{\"collection\":\"c\",\"id\":\"\xff\",\"createdAt\":\"t\",\"updatedAt\":\"t\",\"data\":{}}\n{\"end\":true,\"documents\":1}\n", "incomplete_export"},
		{"cycle-guard", "{\"collection\":\"c\",\"id\":\"1\",\"createdAt\":\"t\",\"updatedAt\":\"t\",\"data\":{}}\n{\"end\":true,\"documents\":1,\"nextCursor\":\"loop\"}\n", CodeInvalidCursor},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			client := newTestClient(t, func(w http.ResponseWriter, r *http.Request) {
				w.Header().Set("Content-Type", mediaNdjson)
				_, _ = io.WriteString(w, tc.body)
			})
			var gotErr error
			for _, err := range client.DB("app").StreamDocuments(context.Background(), &DatabaseExportOptions{PageSize: 10}) {
				if err != nil {
					gotErr = err
					break
				}
			}
			if ErrorCode(gotErr) != tc.code {
				t.Fatalf("expected %q, got %v", tc.code, gotErr)
			}
		})
	}
}

func TestGetManyAndCollectionHelpers(t *testing.T) {
	type userDoc struct {
		Name string `json:"name"`
	}
	client := newTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.Method == http.MethodGet && r.URL.Path == "/databases/app/collections/users/documents":
			where := r.URL.Query().Get("where")
			if !strings.Contains(where, `["a","b","c"]`) {
				t.Errorf("expected sorted deduped keys, got %s", where)
			}
			writeTxTestJSON(t, w, 200, `{"items":[{"id":"c","createdAt":"t","updatedAt":"t","data":{"name":"charlie"}},{"id":"a","createdAt":"t","updatedAt":"t","data":{"name":"alice"}}],"total":0,"limit":3,"offset":0}`)
		case r.Method == http.MethodPut && r.URL.Path == "/databases/app/collections/users/description":
			var body map[string]any
			_ = json.NewDecoder(r.Body).Decode(&body)
			if body["description"] != "v2" || body["expectedDescription"] != "v1" {
				t.Errorf("unexpected description body: %+v", body)
			}
			writeTxTestJSON(t, w, 200, `{"name":"users","mode":"Schema","description":"v2","fields":[],"indexes":[],"relations":[]}`)
		case r.Method == http.MethodPatch && r.URL.Path == "/databases/app/collections/users/documents/a":
			var body map[string]any
			_ = json.NewDecoder(r.Body).Decode(&body)
			writeTxTestJSON(t, w, 200, `{"id":"a","createdAt":"t","updatedAt":"t2","data":{"name":"updated"}}`)
		case r.Method == http.MethodPost && r.URL.Path == "/databases/app/collections/users/bulk/update":
			writeTxTestJSON(t, w, 200, `{"matched":2,"affected":2,"ids":["a","b"]}`)
		case r.Method == http.MethodPost && r.URL.Path == "/databases/app/collections/users/bulk/delete":
			writeTxTestJSON(t, w, 200, `{"matched":1,"affected":1,"ids":["b"]}`)
		default:
			t.Errorf("unexpected %s %s", r.Method, r.URL.String())
			w.WriteHeader(404)
		}
	})
	ctx := context.Background()
	db := client.DB("app")
	col := CollectionOf[userDoc](db, "users")
	if _, err := col.GetMany(ctx, []string{""}, nil); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected validation error for empty id, got %v", err)
	}
	over := make([]string, MaxGetManyIDs+1)
	for i := range over {
		over[i] = "id"
	}
	if _, err := col.GetMany(ctx, over, nil); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected validation error for >500 ids, got %v", err)
	}
	docs, err := col.GetMany(ctx, []string{"c", "b", "a", "c"}, nil)
	if err != nil {
		t.Fatalf("GetMany failed: %v", err)
	}
	if len(docs) != 4 || docs[0].ID != "c" || docs[1] != nil || docs[2].ID != "a" || docs[3].ID != "c" {
		t.Fatalf("unexpected GetMany result: %+v", docs)
	}
	prev := "v1"
	def, err := col.SetDescription(ctx, "v2", &SetDescriptionOptions{ExpectedDescription: &prev})
	if err != nil || def.Description != "v2" {
		t.Fatalf("SetDescription got (%+v, %v)", def, err)
	}
	if col.Untyped().Name() != "users" {
		t.Fatalf("Untyped mismatch")
	}
	if _, err := col.UnsetFields(ctx, "a", []string{"old"}, nil); err != nil {
		t.Fatalf("UnsetFields failed: %v", err)
	}
	if _, err := col.UpdateStruct(ctx, "a", userDoc{Name: "updated"}, nil); err != nil {
		t.Fatalf("UpdateStruct failed: %v", err)
	}
	if bu, err := db.BulkUpdate(ctx, "users", Eq("active", true), Patch{"active": false}); err != nil || bu.Affected != 2 {
		t.Fatalf("BulkUpdate got (%+v, %v)", bu, err)
	}
	if bd, err := db.BulkDelete(ctx, "users", Eq("active", false)); err != nil || bd.Affected != 1 {
		t.Fatalf("BulkDelete got (%+v, %v)", bd, err)
	}
}

func TestCountAggregateSearchExportAndBulkCap(t *testing.T) {
	client := newTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.Method == http.MethodPost && r.URL.Path == "/databases/app/collections/items/aggregate":
			writeTxTestJSON(t, w, 200, `{"rows":[{"count":7},{"count":8}]}`)
		case r.Method == http.MethodPost && r.URL.Path == "/databases/app/collections/items/query":
			writeTxTestJSON(t, w, 200, `{"items":null,"total":0,"limit":10,"offset":0}`)
		case r.Method == http.MethodGet && r.URL.Path == "/databases/app/collections/items/export":
			if r.URL.Query().Get("format") == "json" {
				writeTxTestJSON(t, w, 200, `[{"id":"1","createdAt":"t","updatedAt":"t","data":{"n":1}},{"id":"2","createdAt":"t","updatedAt":"t","data":{"n":2}}]`)
				return
			}
			w.Header().Set("Content-Type", mediaNdjson)
			_, _ = io.WriteString(w, "{\"id\":\"1\",\"createdAt\":\"t\",\"updatedAt\":\"t\",\"data\":{\"n\":1}}\n{\"id\":\"2\",\"createdAt\":\"t\",\"updatedAt\":\"t\",\"data\":{\"n\":2}}\n")
		default:
			w.WriteHeader(404)
		}
	})
	ctx := context.Background()
	col := client.DB("app").Collection("items")
	longFilter := Eq("note", strings.Repeat("x", maxGetQueryBytes+100))
	n, err := col.Count(ctx, &longFilter)
	if err != nil || n != 7 {
		t.Fatalf("Count aggregate fallback got (%d, %v)", n, err)
	}
	if _, err := parseCountField(json.RawMessage(`{"total":"bad"}`), "total"); !strings.Contains(err.Error(), `"total"`) {
		t.Fatalf("expected parseCountField error to name field, got %v", err)
	}
	if _, err := col.Aggregate(ctx, AggregateRequest{Limit: Int(0)}); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected limit validation error, got %v", err)
	}
	if _, err := col.Aggregate(ctx, AggregateRequest{Limit: Int(10001)}); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected limit validation error, got %v", err)
	}
	if _, err := col.Aggregate(ctx, AggregateRequest{Limit: Int(1)}); ErrorCode(err) != CodeAggregateOptionIgnored {
		t.Fatalf("expected aggregate_option_ignored, got %v", err)
	}
	if _, err := col.Search(ctx, "   ", nil); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected blank search error, got %v", err)
	}
	if _, err := col.Search(ctx, "ok", &SearchOptions{Limit: Int(0)}); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected search limit error, got %v", err)
	}
	if _, err := col.Search(ctx, "ok", &SearchOptions{Offset: Int(-1)}); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected search offset error, got %v", err)
	}
	qresp, err := col.RunQuery(ctx, QueryRequest{Where: &longFilter})
	if err != nil || qresp.Items == nil {
		t.Fatalf("expected non-nil empty Items slice, got (%+v, %v)", qresp, err)
	}
	for _, format := range []ExportFormat{ExportNdjson, ExportJSON} {
		exp, err := col.Export(ctx, &ExportOptions{Format: format, Sort: []SortSpec{{Field: "n", Direction: Desc}}})
		if err != nil {
			t.Fatalf("Export(%s) failed: %v", format, err)
		}
		var count int
		for doc, err := range DecodeExport[Document](ctx, exp) {
			if err != nil {
				t.Fatalf("DecodeExport(%s) error: %v", format, err)
			}
			if doc.ID == "" {
				t.Fatalf("empty doc id")
			}
			count++
		}
		if count != 2 {
			t.Fatalf("DecodeExport(%s) expected 2 docs, got %d", format, count)
		}
	}
	big := strings.Repeat("a", 17<<20)
	if _, err := col.BulkInsert(ctx, []Document{{"blob": big}, {"blob": big}}); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected BulkInsert byte cap error, got %v", err)
	}
}

func TestTransactionReceiptAndRecovery(t *testing.T) {
	var phase atomic.Int32
	client := newTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		var req TransactionRequest
		_ = json.NewDecoder(r.Body).Decode(&req)
		if len(req.Prepare) > 0 {
			writeTxTestJSON(t, w, 200, `{"commitTicket":"tkt-1"}`)
			return
		}
		if req.CommitTicket == "tkt-1" {
			if phase.Add(1) == 1 {
				hj, ok := w.(http.Hijacker)
				if ok {
					conn, _, err := hj.Hijack()
					if err == nil {
						conn.Close()
						return
					}
				}
			}
			writeTxTestJSON(t, w, 200, `{"committed":true,"results":[{"op":"Upsert","collection":"users","id":"u1","updatedAt":"t2"}]}`)
			return
		}
		writeTxTestJSON(t, w, 200, `{"committed":true,"results":[{"op":"Update","collection":"users","id":"u1"},{"op":"Delete","collection":"users","id":"u2","missing":true}]}`)
	})
	ctx := context.Background()
	db := client.DB("app")
	bad := db.BeginTransaction().Delete("", "u1")
	if _, err := bad.Commit(ctx); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected empty collection validation error, got %v", err)
	}
	badID := db.BeginTransaction().Update("users", "", Patch{"a": 1}, nil)
	if _, err := badID.Commit(ctx); ErrorCode(err) != CodeValidationError {
		t.Fatalf("expected empty id validation error, got %v", err)
	}
	resp, err := db.Transaction(ctx, func(tx *TransactionBuilder) error {
		tx.ReturnDocuments(false).
			Update("users", "u1", Patch{"n": 1}, &TxUpdateOptions{IfUpdatedAt: "t1"}).
			Delete("users", "u2", TxDeleteOptions{IfExists: true, IfUpdatedAt: "t1"})
		return nil
	})
	if err != nil || len(resp.Results) != 2 || !resp.Results[1].Missing {
		t.Fatalf("Transaction got (%+v, %v)", resp, err)
	}
	if err := confirmTransaction(
		TransactionRequest{Operations: []TransactionOperation{{Op: TxDelete, Collection: "users", ID: "u1"}}},
		&TransactionResponse{Results: []TransactionResultItem{{Op: TxDelete, Collection: "users", ID: "u1", Missing: true}}},
	); ErrorCode(err) != "invalid_response" {
		t.Fatalf("expected invalid_response for unexpected missing, got %v", err)
	}
	if err := confirmTransaction(
		TransactionRequest{Operations: []TransactionOperation{{Op: TxUpsert, Collection: "users", ID: "u1"}}},
		&TransactionResponse{Committed: Bool(false), Results: []TransactionResultItem{{Op: TxUpsert, Collection: "users", ID: "u1"}}},
	); !AsOutcomeUnknown(err) {
		t.Fatalf("expected OutcomeUnknown for committed=false, got %v", err)
	}
	recReq := TransactionRequest{
		Operations: []TransactionOperation{{Op: TxUpsert, Collection: "users", ID: "u1", Data: Patch{"name": "alice"}}},
	}
	if !canRecoverTransaction(recReq) {
		t.Fatalf("expected recReq to be recoverable")
	}
	recResp, err := db.RunRecoverableTransaction(ctx, recReq)
	if err != nil || recResp.Results[0].UpdatedAt != "t2" || phase.Load() < 2 {
		t.Fatalf("RunRecoverableTransaction got (%+v, %v, phase=%d)", recResp, err, phase.Load())
	}
}

func AsOutcomeUnknown(err error) bool {
	sdkErr, ok := AsSdkError(err)
	return ok && sdkErr.OutcomeUnknown
}

func TestLenientDecode(t *testing.T) {
	type item struct {
		Count int `json:"count"`
	}
	client := newTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		writeTxTestJSON(t, w, 200, `{"items":[{"id":"ok1","createdAt":"t1","updatedAt":"t1","data":{"count":42}},{"id":"bad1","createdAt":"t1","updatedAt":"t1","data":{"count":"not-a-number"}},{"id":"bad2","createdAt":"t1","updatedAt":"t1","data":null},{"id":"ok2","createdAt":"t2","updatedAt":"t2","data":{"count":7}}],"total":4,"nextCursor":"c2"}`)
	})
	ctx := context.Background()
	col := CollectionOf[item](client.DB("app"), "items")
	check := func(label string, res *LenientQueryResponse[item], err error) {
		t.Helper()
		if err != nil {
			t.Fatalf("%s failed: %v", label, err)
		}
		if len(res.Items) != 2 || res.Items[0].ID != "ok1" || res.Items[0].Data.Count != 42 || res.Items[1].ID != "ok2" {
			t.Fatalf("%s unexpected items: %+v", label, res.Items)
		}
		if len(res.Undecodable) != 2 || res.Undecodable[0].ID != "bad1" || res.Undecodable[0].Err == nil || res.Undecodable[1].ID != "bad2" {
			t.Fatalf("%s unexpected undecodable: %+v", label, res.Undecodable)
		}
		if res.Total == nil || *res.Total != 4 || !res.HasMore || res.NextCursor != "c2" {
			t.Fatalf("%s unexpected metadata: %+v", label, res)
		}
		if !bytes.Contains(res.Undecodable[0].Raw, []byte("not-a-number")) {
			t.Fatalf("%s expected raw JSON preserved, got %s", label, res.Undecodable[0].Raw)
		}
	}
	r1, err := col.RunQueryLenient(ctx, QueryRequest{})
	check("RunQueryLenient", r1, err)
	r2, err := col.ListLenient(ctx, &ListOptions{Limit: Int(10)})
	check("ListLenient", r2, err)
	r3, err := col.SearchLenient(ctx, "hello", &SearchOptions{Limit: Int(10)})
	check("SearchLenient", r3, err)
	r4, err := col.Query().WhereEq("active", true).Limit(10).RunLenient(ctx)
	check("QueryBuilder.RunLenient", r4, err)
	var sdkErr *SdkError
	if errors.As(r1.Undecodable[0].Err, &sdkErr) {
		t.Fatalf("expected raw decode error on undecodable row, got %v", sdkErr)
	}
}
