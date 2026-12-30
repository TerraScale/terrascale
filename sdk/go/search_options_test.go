package terrascale

import (
	"io"
	"net/http"
	"net/http/httptest"
	"testing"
)

func TestSearchBuilderAndLenientSearchCarryTheScoredOptions(t *testing.T) {
	var sent string
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		sent = r.Method + " " + r.URL.RawQuery + " " + string(raw)
		writeJSON(w, 200, `{"items":[{"id":"a","createdAt":"t","updatedAt":"t","data":{},"score":2.5}],"total":1,"limit":20,"offset":0}`)
	}))
	defer srv.Close()
	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "ts_key_test", MaxAttempts: 1})
	if err != nil {
		t.Fatal(err)
	}
	posts := CollectionOf[Document](client.DB("main"), "posts")
	builder := posts.SearchQuery("casa").Match(MatchAny).Languages(LanguagePortuguese, LanguageEnglish).Scores(true)
	out, err := builder.Run(t.Context())
	if err != nil {
		t.Fatal(err)
	}
	if want := "GET languages=pt%2Cen&match=any&q=casa&scores=true "; sent != want {
		t.Fatalf("sent %q", sent)
	}
	if out.Items[0].Score == nil || *out.Items[0].Score != 2.5 {
		t.Fatalf("score: %+v", out.Items[0])
	}
	if _, err := builder.Vector("embedding", []float64{1, 0}).Run(t.Context()); err != nil {
		t.Fatal(err)
	}
	if want := `POST  {"query":"casa","match":"any","languages":["pt","en"],"scores":true,"vector":{"field":"embedding","vector":[1,0]}}`; sent != want {
		t.Fatalf("sent %q", sent)
	}
	lenient, err := posts.SearchLenient(t.Context(), "casa", &SearchOptions{Scores: true})
	if err != nil {
		t.Fatal(err)
	}
	if lenient.Items[0].Score == nil || *lenient.Items[0].Score != 2.5 {
		t.Fatalf("lenient score: %+v", lenient.Items[0])
	}
}
