package terrascale

import (
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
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

func TestTransactionBuilderChecksAVersionWithoutWriting(t *testing.T) {
	const version = "2026-12-30T11:00:00.1234567Z"
	var sent string
	calls := 0
	client := newTestClient(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		sent = string(raw)
		calls++
		if calls == 2 {
			writeJSON(w, 412, `{"code":"precondition_failed","message":"changed","operation":{"index":0,"collection":"rules","id":"tax"}}`)
			return
		}
		writeJSON(w, 200, `{"committed":true,"results":[{"op":"Check","collection":"rules","id":"tax","document":null},{"op":"Upsert","collection":"c","id":"a","updatedAt":"v2"}]}`)
	})
	build := func() *TransactionBuilder {
		return client.DB("main").BeginTransaction().Check("rules", "tax", version).Upsert("c", "a", Document{"n": 1})
	}
	out, err := build().Commit(t.Context())
	if err != nil {
		t.Fatal(err)
	}
	want := `{"operations":[{"op":"Check","collection":"rules","id":"tax","ifUpdatedAt":"` + version + `"},{"op":"Upsert","collection":"c","id":"a","data":{"n":1}}]}`
	if sent != want {
		t.Fatalf("sent %s", sent)
	}
	if out.Results[0].Op != TxCheck || out.Results[0].Document != nil || out.Results[0].UpdatedAt != "" {
		t.Fatalf("results: %+v", out.Results)
	}
	_, err = build().Commit(t.Context())
	failure, ok := AsSdkError(err)
	if !ok || failure.Status != 412 || failure.Operation == nil || failure.Operation.Index != 0 || failure.Operation.ID != "tax" {
		t.Fatalf("stale check: %+v", err)
	}
	for _, args := range [][3]string{{"", "tax", version}, {"rules", "", version}, {"rules", "tax", ""}} {
		if _, err := client.DB("main").BeginTransaction().Check(args[0], args[1], args[2]).Commit(t.Context()); ErrorCode(err) != CodeValidationError {
			t.Fatalf("%q: %v", args, err)
		}
	}
	if calls != 2 {
		t.Fatalf("a refused check was sent: %d calls", calls)
	}
}

func TestRequestEncodersMatchEncodingJSON(t *testing.T) {
	texts := []string{"", "short", "exactly8", "a longer plain text without stops", "quote \" at nine", "1234567\\", "12345678\n", "caf\u00e9 \U0001F680 end", "line\u2028sep and more", "\x01\x1f", "tab\there", "back\bspace", "bad \xff byte", "<b>&amp;</b>", strings.Repeat("x", 64) + "\"" + strings.Repeat("\u00fc", 9)}
	where := Eq("n", 1)
	var requests []any
	for _, text := range texts {
		requests = append(requests,
			&TransactionRequest{ReturnDocuments: Bool(true), CommitTicket: text, Prepare: []TransactionOperation{{Op: TxDelete, Collection: text, ID: "x", IfExists: true}}, Operations: []TransactionOperation{
				{Op: TxCheck, Collection: text, ID: text, IfUpdatedAt: text},
				{Op: TxCreate, Collection: "c", Data: Document{"text": text, text: 1.5}},
				{Op: TxUpdate, Collection: "c", ID: "i", Data: json.RawMessage(`{"a":[1,{"b":null}]}`)},
			}},
			&SearchRequest{Query: text, Limit: Int(3), Offset: Int(1), Where: &where, Include: []IncludeSpec{{Relation: "r", As: text}}, Select: []string{text}, IncludeTotal: Bool(false), Match: MatchAny, Languages: []SearchLanguage{"pt", "en"}, Scores: true, IDsOnly: true, Vector: &SearchVector{Field: text, Vector: []float64{1, -0.25, 1e-7, 1e21}}},
			&VectorSearchRequest{Field: text, Vector: []float64{0.1, 2}, Where: &where, Limit: Int(5)},
		)
	}
	requests = append(requests, &TransactionRequest{}, &SearchRequest{}, &VectorSearchRequest{})
	for _, request := range requests {
		var want strings.Builder
		enc := json.NewEncoder(&want)
		enc.SetEscapeHTML(false)
		if err := enc.Encode(request); err != nil {
			t.Fatal(err)
		}
		got, err := marshalJSON(request)
		if err != nil || string(got) != strings.TrimSuffix(want.String(), "\n") {
			t.Fatalf("got  %s (%v)\nwant %s", got, err, want.String())
		}
	}
	for _, bad := range []string{`{"a":}`, `{"a":1`, `{"a":1} x`, ``} {
		if _, err := marshalJSON(&TransactionRequest{Operations: []TransactionOperation{{Op: TxCreate, Collection: "c", Data: json.RawMessage(bad)}}}); err == nil {
			t.Fatalf("%q was sent", bad)
		}
	}
}

func TestStringDecodingMatchesEncodingJSONAtEveryOffset(t *testing.T) {
	for _, stop := range []string{`\"`, `\\`, `\n`, `\u00e9`, "\u00e9", "\U0001F680", "\x1f", "\xff", `\x`} {
		for before := range 18 {
			for after := range 10 {
				raw := []byte(`"` + strings.Repeat("a", before) + stop + strings.Repeat("b", after) + `"`)
				var want string
				wantErr := json.Unmarshal(raw, &want)
				got, ok := fastUnmarshal[string](raw)
				if ok && (wantErr != nil || *got != want) {
					t.Fatalf("%q: got %q, want %q (%v)", raw, *got, want, wantErr)
				}
				if !ok && wantErr == nil && stop != "\xff" {
					t.Fatalf("%q was refused", raw)
				}
			}
		}
	}
}
