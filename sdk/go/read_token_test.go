package terrascale

import (
	"context"
	"encoding/base64"
	"fmt"
	"net/http"
	"net/http/httptest"
	"slices"
	"strings"
	"testing"
	"time"
)

func TestReadTokenBelongsToTheUserItWasIssuedTo(t *testing.T) {
	claims := fmt.Sprintf(`{"p":"p","s":"read","exp":%d}`, time.Now().Unix()+3600)
	prefix := "v0." + base64.RawURLEncoding.EncodeToString([]byte(claims)) + "."
	var sent []string
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		auth := strings.TrimPrefix(r.Header.Get("Authorization"), "Bearer ")
		sent = append(sent, r.URL.Path+" "+strings.Replace(auth, prefix, "read:", 1))
		if auth != "" && !strings.HasPrefix(auth, "v0.") {
			w.Header().Set(HeaderReadToken, prefix+auth)
		}
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"id":"a","data":{},"createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z"}`))
	}))
	defer server.Close()
	user := ""
	client, err := NewClient(ClientOptions{URL: server.URL, TokenProvider: func(context.Context, TokenRequest) (string, error) { return user, nil }})
	if err != nil {
		t.Fatal(err)
	}
	for _, next := range []string{"ana", "ana", "bob", "bob", ""} {
		user = next
		if _, err := client.DB("d").Collection("c").Get(context.Background(), "a", nil); err != nil {
			t.Fatal(err)
		}
	}
	path := "/databases/d/collections/c/documents/a "
	want := []string{path + "ana", "/projects/p" + path + "read:ana", path + "bob", "/projects/p" + path + "read:bob", path}
	if !slices.Equal(sent, want) {
		t.Fatalf("sent %q, want %q", sent, want)
	}
}

func TestGroupFiltersKeepTheirFields(t *testing.T) {
	home := InGroups([]string{"home"}, [][]any{{"a"}})
	work := InGroups([]string{"work"}, [][]any{{"a"}})
	first, err := appendCanonicalFilter(nil, &home)
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(first), `"fields":["home"]`) {
		t.Fatalf("query filter %s has no fields", first)
	}
	if string(appendCanonFilter(nil, &home, new([]uintptr))) == string(appendCanonFilter(nil, &work, new([]uintptr))) {
		t.Fatal("live cache keys of different fields are equal")
	}
}
