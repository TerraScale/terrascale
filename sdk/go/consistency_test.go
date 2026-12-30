package terrascale

import (
	"encoding/json"
	"errors"
	"net/http"
	"net/http/httptest"
	"sync/atomic"
	"testing"
)

func consistencyServer(t *testing.T, code string, failures int32) (*Client, *atomic.Int32) {
	t.Helper()
	var calls atomic.Int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		if calls.Add(1) <= failures {
			w.WriteHeader(http.StatusServiceUnavailable)
			_ = json.NewEncoder(w).Encode(map[string]string{"code": code, "message": "try later"})
			return
		}
		w.WriteHeader(http.StatusCreated)
		_, _ = w.Write([]byte(`{"id":"a","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"n":1}}`))
	}))
	t.Cleanup(srv.Close)
	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "ts_key_test"})
	if err != nil {
		t.Fatal(err)
	}
	return client, &calls
}

func TestStrongOwnerUnavailableIsRetriedForCreates(t *testing.T) {
	client, calls := consistencyServer(t, CodeStrongOwnerUnavailable, 1)
	if _, err := client.DB("main").Collection("items").Insert(t.Context(), map[string]any{"n": 1}); err != nil {
		t.Fatalf("the create was not retried: %v", err)
	}
	if calls.Load() != 2 {
		t.Fatalf("calls = %d, want 2", calls.Load())
	}
}

func TestStrongOutcomeUnknownIsNotRetriedForCreates(t *testing.T) {
	client, calls := consistencyServer(t, CodeStrongOutcomeUnknown, 5)
	_, err := client.DB("main").Collection("items").Insert(t.Context(), map[string]any{"n": 1})
	var failure *SdkError
	if !errors.As(err, &failure) || !failure.OutcomeUnknown || failure.Code != CodeStrongOutcomeUnknown {
		t.Fatalf("err = %v, want an unknown outcome", err)
	}
	if calls.Load() != 1 {
		t.Fatalf("calls = %d, want 1", calls.Load())
	}
}

func TestQueueSendIsRepeatedOnlyWhenNothingWasStored(t *testing.T) {
	for code, want := range map[string]int32{CodeQueueMoving: 2, "queue_owner_unavailable": 1} {
		client, calls := consistencyServer(t, code, 1)
		_, err := client.DB("main").Queue("jobs").Send(t.Context(), map[string]any{"n": 1}, nil)
		if (err == nil) != (want == 2) || calls.Load() != want {
			t.Fatalf("%s: calls = %d, want %d, err = %v", code, calls.Load(), want, err)
		}
	}
}
