package terrascale

import (
	"context"
	"io"
	"net/http"
	"net/http/httptest"
	"strconv"
	"strings"
	"sync"
	"testing"
)

type landing struct {
	mu   sync.Mutex
	seen []string
}

func (l *landing) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	l.mu.Lock()
	l.seen = append(l.seen, r.Method+" "+r.URL.Path+" key="+r.Header.Get("Authorization"))
	l.mu.Unlock()
	w.Header().Set("Content-Type", "application/json")
	_, _ = w.Write([]byte(`{"id":"a","data":{"n":1},"createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","deleted":true}`))
}

func TestWritesDoNotFollowRedirects(t *testing.T) {
	writes := map[string]func(context.Context, *Client) error{
		"insert": func(ctx context.Context, c *Client) error {
			_, err := c.DB("d").Collection("c").Insert(ctx, Document{"n": 1})
			return err
		},
		"update": func(ctx context.Context, c *Client) error {
			_, err := c.DB("d").Collection("c").Update(ctx, "a", Patch{"n": 1}, nil)
			return err
		},
		"upsert": func(ctx context.Context, c *Client) error {
			_, err := c.DB("d").Collection("c").Upsert(ctx, "a", Document{"n": 1}, nil)
			return err
		},
		"delete": func(ctx context.Context, c *Client) error {
			_, err := c.DB("d").Collection("c").Delete(ctx, "a", nil)
			return err
		},
		"bulk insert": func(ctx context.Context, c *Client) error {
			_, err := c.DB("d").Collection("c").BulkInsert(ctx, []Document{{"n": 1}})
			return err
		},
		"bulk update": func(ctx context.Context, c *Client) error {
			_, err := c.DB("d").Collection("c").BulkUpdate(ctx, Eq("n", 1), Patch{"n": 2})
			return err
		},
		"bulk delete": func(ctx context.Context, c *Client) error {
			_, err := c.DB("d").Collection("c").BulkDelete(ctx, Eq("n", 1))
			return err
		},
		"live insert": func(ctx context.Context, c *Client) error {
			session := c.DB("d").Live(nil)
			defer session.Close()
			_, err := session.Mutate().Insert(ctx, "c", Document{"n": 1}, nil).WaitWritten(ctx)
			return err
		},
		"live delete": func(ctx context.Context, c *Client) error {
			session := c.DB("d").Live(nil)
			defer session.Close()
			_, err := session.Mutate().Delete(ctx, "c", "a").WaitWritten(ctx)
			return err
		},
		"enqueue": func(ctx context.Context, c *Client) error {
			queues, err := c.DB("d").Queues(nil)
			if err != nil {
				return err
			}
			queue, err := QueueOf[int](queues, "q")
			if err != nil {
				return err
			}
			_, err = queue.Enqueue(ctx, 1, nil)
			return err
		},
		"put file": func(ctx context.Context, c *Client) error {
			_, err := c.Files("p").PutObjectString(ctx, "b", "k", "text", nil)
			return err
		},
		"put file stream": func(ctx context.Context, c *Client) error {
			_, err := c.Files("p").PutObject(ctx, "b", "k", io.LimitReader(strings.NewReader("text"), 4), nil)
			return err
		},
		"delete file": func(ctx context.Context, c *Client) error {
			_, err := c.Files("p").DeleteObject(ctx, "b", "k")
			return err
		},
		"create bucket": func(ctx context.Context, c *Client) error {
			_, err := c.Files("p").CreateBucket(ctx, "b")
			return err
		},
	}
	for _, status := range []int{301, 302, 303, 307, 308} {
		final := &landing{}
		target := httptest.NewServer(final)
		address := strings.Replace(target.URL, "127.0.0.1", "localhost", 1)
		source := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			http.Redirect(w, r, address+r.URL.RequestURI(), status)
		}))
		for _, httpClient := range []*http.Client{nil, {}} {
			client, err := NewClient(ClientOptions{URL: source.URL, APIKey: "secret", HTTPClient: httpClient})
			if err != nil {
				t.Fatal(err)
			}
			for name, write := range writes {
				t.Run(strconv.Itoa(status)+" "+name, func(t *testing.T) {
					failure, ok := AsSdkError(write(t.Context(), client))
					if !ok {
						t.Fatal("the write was reported as saved")
					}
					if want := "This address redirects to " + address + ". Use that as the base URL."; failure.Message != want || failure.Code != CodeRedirected || failure.Status != status {
						t.Fatalf("got %s %d %q, want %q", failure.Code, failure.Status, failure.Message, want)
					}
					if len(final.seen) != 0 {
						t.Fatalf("arrived at the other address: %v", final.seen)
					}
				})
			}
			if _, err := client.DB("d").Collection("c").Get(t.Context(), "a", nil); err != nil {
				t.Fatal(err)
			}
			if want := "GET /databases/d/collections/c/documents/a key="; len(final.seen) != 1 || final.seen[0] != want {
				t.Fatalf("got %v, want one %q", final.seen, want)
			}
			final.seen = nil
		}
		source.Close()
		target.Close()
	}
}
