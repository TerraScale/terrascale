package nethttp_test

import (
	"net/http"
	"testing"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
	"github.com/TerraScale/terrascale/sdk/guest-go/nethttp"
)

func TestHandlerAdapter(t *testing.T) {
	r := ts.NewRouter()
	nethttp.Handle(r, "GET", "/std/{name}", http.HandlerFunc(func(w http.ResponseWriter, rq *http.Request) {
		http.SetCookie(w, &http.Cookie{Name: "s", Value: "1", HttpOnly: true, Path: "/"})
		w.Header().Set("x-std", "yes")
		w.WriteHeader(201)
		_, _ = w.Write([]byte("hi " + rq.PathValue("name")))
	}))
	resp := r.Dispatch(&ts.Request{Method: "GET", Path: "/std/alice"})
	if resp.Status != 201 || string(resp.Body) != "hi alice" || len(resp.Cookies) != 1 || resp.Cookies[0].Name != "s" {
		t.Fatalf("http.Handler adapter failed: %d %q %#v", resp.Status, resp.Body, resp.Cookies)
	}
}
