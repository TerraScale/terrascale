package main

import (
	"context"
	"io"
	"net/http"
	"strings"
	"sync/atomic"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

type fixtureTransport struct {
	route  func(*http.Request) []byte
	chunk  int
	served atomic.Int32
}

type chunkedBody struct {
	bytes  []byte
	offset int
	chunk  int
}

func (b *chunkedBody) Read(p []byte) (int, error) {
	if b.offset >= len(b.bytes) {
		return 0, io.EOF
	}
	n := min(len(p), b.chunk, len(b.bytes)-b.offset)
	copy(p, b.bytes[b.offset:b.offset+n])
	b.offset += n
	return n, nil
}

func (b *chunkedBody) Close() error {
	return nil
}

type pendingBody struct {
	ctx context.Context
}

func (b *pendingBody) Read([]byte) (int, error) {
	<-b.ctx.Done()
	return 0, io.EOF
}

func (b *pendingBody) Close() error {
	return nil
}

func (f *fixtureTransport) RoundTrip(req *http.Request) (*http.Response, error) {
	if req.Body != nil {
		_, _ = io.Copy(io.Discard, req.Body)
		_ = req.Body.Close()
	}
	bytes := f.route(req)
	if bytes == nil {
		return &http.Response{
			StatusCode:    http.StatusNotFound,
			Status:        "404 Not Found",
			Header:        http.Header{"Content-Type": {"application/json"}},
			Body:          io.NopCloser(strings.NewReader(`{"code":"not_found","message":"fixture route"}`)),
			ContentLength: -1,
			Request:       req,
			Proto:         "HTTP/1.1",
			ProtoMajor:    1,
			ProtoMinor:    1,
		}, nil
	}
	var body io.ReadCloser
	if f.served.Add(1) == 1 {
		body = &chunkedBody{bytes: bytes, chunk: f.chunk}
	} else {
		body = &pendingBody{ctx: req.Context()}
	}
	return &http.Response{
		StatusCode:    http.StatusOK,
		Status:        "200 OK",
		Header:        http.Header{"Content-Type": {"text/event-stream"}, "Cache-Control": {"no-store"}},
		Body:          body,
		ContentLength: -1,
		Request:       req,
		Proto:         "HTTP/1.1",
		ProtoMajor:    1,
		ProtoMinor:    1,
	}, nil
}

func fakeDatabase(route func(*http.Request) []byte, chunk int) *ts.Database {
	client, err := ts.NewClient(ts.ClientOptions{
		URL:        "http://bench.invalid",
		APIKey:     "tsk_bench",
		HTTPClient: &http.Client{Transport: &fixtureTransport{route: route, chunk: chunk}},
		Timeout:    -1,
	})
	if err != nil {
		fatal(err)
	}
	return client.DBForProject("proj_bench", "benchdb")
}

func isLive(req *http.Request) bool {
	return req.Method == http.MethodPost && strings.HasSuffix(req.URL.Path, "/live")
}

func isEvents(req *http.Request) bool {
	return strings.HasSuffix(req.URL.Path, "/events")
}
