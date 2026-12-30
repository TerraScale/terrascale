package terrascale

import (
	"io"
	"net/http"
	"net/http/httptest"
	"testing"
)

func TestTransactionBuilderSendsVersionsAndCompactAnswers(t *testing.T) {
	var sent string
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		sent = string(raw)
		writeJSON(w, 200, `{"results":[{"op":"Update","collection":"c","id":"a","updatedAt":"v2"},{"op":"Upsert","collection":"c","id":"b","updatedAt":"v3"},{"op":"Delete","collection":"c","id":"x","missing":true},{"op":"Delete","collection":"c","id":"y"}]}`)
	}))
	defer srv.Close()
	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "ts_key_test", MaxAttempts: 1})
	if err != nil {
		t.Fatal(err)
	}
	tx := client.DB("main").BeginTransaction().
		Update("c", "a", Patch{"n": 1}, &TxUpdateOptions{IfUpdatedAt: "v1"}).
		Upsert("c", "b", Document{"n": 2}, TxUpsertOptions{IfUpdatedAt: "v0"}).
		Delete("c", "x", TxDeleteOptions{IfExists: true, IfUpdatedAt: "v9"}).
		Delete("c", "y").
		ReturnDocuments(false)
	out, err := tx.Commit(t.Context())
	if err != nil {
		t.Fatal(err)
	}
	want := `{"returnDocuments":false,"operations":[{"op":"Update","collection":"c","id":"a","data":{"n":1},"ifUpdatedAt":"v1"},` +
		`{"op":"Upsert","collection":"c","id":"b","data":{"n":2},"ifUpdatedAt":"v0"},` +
		`{"op":"Delete","collection":"c","id":"x","ifExists":true,"ifUpdatedAt":"v9"},` +
		`{"op":"Delete","collection":"c","id":"y"}]}`
	if sent != want {
		t.Fatalf("sent %s", sent)
	}
	if out.Results[0].UpdatedAt != "v2" || out.Results[0].Document != nil || !out.Results[2].Missing {
		t.Fatalf("results: %+v", out.Results)
	}
	if req := client.DB("main").BeginTransaction().Delete("c", "y").ToRequest(); req.ReturnDocuments != nil {
		t.Fatal("returnDocuments is left out by default")
	}
}
