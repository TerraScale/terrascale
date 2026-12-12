package terrascale

import (
	"context"
	"io"
	"net/http"
	"strings"
	"sync/atomic"
	"testing"
)

type roundTripFunc func(*http.Request) (*http.Response, error)

func (f roundTripFunc) RoundTrip(req *http.Request) (*http.Response, error) {
	return f(req)
}

func jsonResponse(status int, body string) *http.Response {
	return &http.Response{
		StatusCode: status,
		Status:     http.StatusText(status),
		Header:     http.Header{"Content-Type": []string{"application/json"}},
		Body:       io.NopCloser(strings.NewReader(body)),
	}
}

func TestComputeHostingQueueMailErrorClassification(t *testing.T) {
	nonRetryable503 := []string{
		CodeHostingDisabled,
		CodeProjectEmailUnavailable,
		CodeAppRegionExcluded,
		CodeAppPrimaryRequired,
		CodeAppCatalogRefreshing,
	}
	for _, code := range nonRetryable503 {
		for _, idempotent := range []bool{false, true} {
			err := NewSdkError(KindHTTP, code, "blocked", http.StatusServiceUnavailable, nil).markOutcome(idempotent)
			if err.Retryable() {
				t.Fatalf("%s (idempotent=%v): expected Retryable=false", code, idempotent)
			}
			if err.OutcomeUnknown {
				t.Fatalf("%s (idempotent=%v): expected OutcomeUnknown=false", code, idempotent)
			}
			if streamReconnectable(err) {
				t.Fatalf("%s: expected streamReconnectable=false", code)
			}
		}
	}

	for _, code := range []string{CodeAppOutcomeUnconfirmed, CodeAppCatalogPending} {
		for _, idempotent := range []bool{false, true} {
			err := NewSdkError(KindHTTP, code, "unconfirmed", http.StatusServiceUnavailable, nil).markOutcome(idempotent)
			if err.Retryable() {
				t.Fatalf("%s (idempotent=%v): expected Retryable=false", code, idempotent)
			}
			if !err.OutcomeUnknown {
				t.Fatalf("%s (idempotent=%v): expected OutcomeUnknown=true", code, idempotent)
			}
			if streamReconnectable(err) {
				t.Fatalf("%s: expected streamReconnectable=false", code)
			}
		}
	}

	for _, idempotent := range []bool{false, true} {
		err := NewSdkError(KindHTTP, CodeQueueFull, "limit reached", http.StatusTooManyRequests, nil).markOutcome(idempotent)
		if err.Category != CategoryRateLimited {
			t.Fatalf("queue_full: expected CategoryRateLimited, got %s", err.Category)
		}
		if err.Retryable() {
			t.Fatalf("queue_full (idempotent=%v): expected Retryable=false", idempotent)
		}
		if err.OutcomeUnknown {
			t.Fatalf("queue_full (idempotent=%v): expected OutcomeUnknown=false", idempotent)
		}
		if streamReconnectable(err) {
			t.Fatalf("queue_full: expected streamReconnectable=false")
		}
	}

	rateLimited := NewSdkError(KindHTTP, CodeRateLimited, "slow down", http.StatusTooManyRequests, nil).markOutcome(false)
	if !rateLimited.Retryable() || rateLimited.OutcomeUnknown {
		t.Fatalf("rate_limited: expected Retryable=true, OutcomeUnknown=false")
	}

	for _, code := range []string{CodeAppPrimaryUnavailable, CodeComputeUnavailable, CodeQueueUnavailable} {
		idemErr := NewSdkError(KindHTTP, code, "transient", http.StatusServiceUnavailable, nil).markOutcome(true)
		if !idemErr.Retryable() || idemErr.OutcomeUnknown {
			t.Fatalf("%s (idempotent=true): expected Retryable=true, OutcomeUnknown=false", code)
		}
		mutErr := NewSdkError(KindHTTP, code, "transient", http.StatusServiceUnavailable, nil).markOutcome(false)
		if mutErr.Retryable() || !mutErr.OutcomeUnknown {
			t.Fatalf("%s (idempotent=false): expected Retryable=false, OutcomeUnknown=true", code)
		}
	}
}

func TestTransportDoesNotRetryNonRetryableOrUnconfirmedCodes(t *testing.T) {
	cases := []struct {
		name            string
		method          string
		idem            bool
		status          int
		code            string
		wantCalls       int32
		wantRetryable   bool
		wantUnconfirmed bool
	}{
		{"hosting_disabled_get", http.MethodGet, true, http.StatusServiceUnavailable, CodeHostingDisabled, 1, false, false},
		{"project_email_unavailable_post", http.MethodPost, false, http.StatusServiceUnavailable, CodeProjectEmailUnavailable, 1, false, false},
		{"app_region_excluded_get", http.MethodGet, true, http.StatusServiceUnavailable, CodeAppRegionExcluded, 1, false, false},
		{"app_primary_required_post", http.MethodPost, false, http.StatusServiceUnavailable, CodeAppPrimaryRequired, 1, false, false},
		{"app_catalog_refreshing_delete", http.MethodDelete, true, http.StatusServiceUnavailable, CodeAppCatalogRefreshing, 1, false, false},
		{"app_outcome_unconfirmed_delete", http.MethodDelete, true, http.StatusServiceUnavailable, CodeAppOutcomeUnconfirmed, 1, false, true},
		{"app_outcome_unconfirmed_post", http.MethodPost, false, http.StatusServiceUnavailable, CodeAppOutcomeUnconfirmed, 1, false, true},
		{"app_catalog_pending_post", http.MethodPost, false, http.StatusServiceUnavailable, CodeAppCatalogPending, 1, false, true},
		{"queue_full_post", http.MethodPost, false, http.StatusTooManyRequests, CodeQueueFull, 1, false, false},
		{"queue_full_get", http.MethodGet, true, http.StatusTooManyRequests, CodeQueueFull, 1, false, false},
		{"rate_limited_retries", http.MethodPost, false, http.StatusTooManyRequests, CodeRateLimited, 3, true, false},
		{"app_primary_unavailable_get_retries", http.MethodGet, true, http.StatusServiceUnavailable, CodeAppPrimaryUnavailable, 3, true, false},
		{"app_primary_unavailable_post_unknown", http.MethodPost, false, http.StatusServiceUnavailable, CodeAppPrimaryUnavailable, 1, false, true},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			var calls atomic.Int32
			httpClient := &http.Client{
				Transport: roundTripFunc(func(req *http.Request) (*http.Response, error) {
					calls.Add(1)
					return jsonResponse(tc.status, `{"code":"`+tc.code+`","message":"test failure"}`), nil
				}),
			}
			cfg := newTransportConfig("https://api.example.test", "", nil, httpClient, nil, DefaultTimeout, 3, false)
			tr := newTransport(cfg, "token", nil, nil, "")
			err := tr.do(context.Background(), &call{
				method: tc.method,
				path:   "/projects/p1/test",
				idem:   tc.idem,
			}, &struct{}{})
			sdkErr, ok := AsSdkError(err)
			if !ok {
				t.Fatalf("expected *SdkError, got %v", err)
			}
			if sdkErr.Code != tc.code {
				t.Fatalf("expected code %q, got %q", tc.code, sdkErr.Code)
			}
			if got := calls.Load(); got != tc.wantCalls {
				t.Fatalf("expected %d attempts, got %d", tc.wantCalls, got)
			}
			if sdkErr.Retryable() != tc.wantRetryable {
				t.Fatalf("expected Retryable=%v, got %v", tc.wantRetryable, sdkErr.Retryable())
			}
			if sdkErr.OutcomeUnknown != tc.wantUnconfirmed {
				t.Fatalf("expected OutcomeUnknown=%v, got %v", tc.wantUnconfirmed, sdkErr.OutcomeUnknown)
			}
		})
	}
}
