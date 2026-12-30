package ts

import (
	"encoding/json"
	"errors"
	"math"
	"runtime/debug"
	"strings"
	"testing"
)

type customErr struct {
	msg   string
	cause error
}

func (e *customErr) Error() string { return e.msg }
func (e *customErr) Unwrap() error { return e.cause }

func TestTelemetryCaptureEventMetricTagsAndCaps(t *testing.T) {
	ResetTelemetryScope()
	var seen []map[string]any
	SetHostTransport(func(module string, frame []byte) ([]byte, error) {
		if module != "ts_telemetry" {
			t.Fatalf("unexpected module: %s", module)
		}
		f, err := ReadFrame(frame)
		if err != nil {
			t.Fatalf("read frame: %v", err)
		}
		var meta map[string]any
		if err := DecodeMeta(f, &meta); err != nil {
			t.Fatalf("decode meta: %v", err)
		}
		seen = append(seen, meta)
		var result any = map[string]any{}
		if meta["op"] == "captureError" {
			result = map[string]any{"id": "go-err-1"}
		}
		return EncodeFrame(f.Format, map[string]any{"ok": true, "result": result}, nil)
	})
	defer SetHostTransport(nil)

	SetTelemetryTags(map[string]string{"tenant": "acme", "route": "/orders"})
	root := errors.New("connection reset")
	wrapped := &customErr{msg: "save order failed", cause: root}

	id := CaptureError(wrapped, CaptureOptions{
		Level:       TelemetryLevelWarn,
		Fingerprint: []string{"orders", "save"},
		Tags:        map[string]string{"step": "insert"},
		Extra:       map[string]any{"orderId": "o-1"},
	})
	if id != "go-err-1" {
		t.Fatalf("expected id go-err-1, got %q", id)
	}

	Event("order.created", map[string]any{"total": 99})
	Telemetry.Count("orders.total", 1, nil)
	Telemetry.Gauge("queue.depth", 4, nil)
	Telemetry.Distribution("order.ms", 12.5, map[string]string{"route": "/override"})
	Metric("ignored.nan", MetricGauge, math.NaN(), nil)

	for i := 0; i < 60; i++ {
		Telemetry.Count("burst", 1, nil)
	}

	if len(seen) < 5 {
		t.Fatalf("expected at least 5 telemetry calls, got %d", len(seen))
	}
	first := seen[0]
	if first["op"] != "captureError" || first["level"] != "warn" {
		t.Fatalf("unexpected capture payload: %#v", first)
	}
	if first["type"] != "*ts.customErr" {
		t.Fatalf("expected *ts.customErr, got %v", first["type"])
	}
	if !strings.Contains(first["stack"].(string), "Caused by:") {
		t.Fatalf("expected cause chain in stack, got %v", first["stack"])
	}
	tags := first["tags"].(map[string]any)
	if tags["tenant"] != "acme" || tags["route"] != "/orders" || tags["step"] != "insert" {
		t.Fatalf("unexpected tags: %#v", tags)
	}

	metricCount := 0
	for _, m := range seen {
		if m["op"] == "metric" {
			metricCount++
		}
	}
	if metricCount != 50 {
		t.Fatalf("expected metric cap 50, got %d", metricCount)
	}

	if got := TelemetryScript(); got != `<script defer src="/_ts/o.js"></script>` {
		t.Fatalf("unexpected script tag: %s", got)
	}
	if got := TelemetryScriptWith("javascript:alert(1)", `n"1`); got != `<script defer src="/_ts/o.js" nonce="n&quot;1"></script>` {
		t.Fatalf("unexpected escaped script tag: %s", got)
	}
	if got := AutoUpdateScript(&Request{Mount: "/"}); got != `<script defer src="/_ts/u.js"></script>` {
		t.Fatalf("unexpected root update tag: %s", got)
	}
	options := AutoUpdateOptions{Idle: 20, Every: 90, Nonce: `n"1`}
	if got := AutoUpdateScript(&Request{Mount: "/a&b/"}, options); got != `<script defer src="/a&amp;b/_ts/u.js" data-idle="20" data-every="90" nonce="n&quot;1"></script>` {
		t.Fatalf("unexpected escaped update tag: %s", got)
	}
}

func TestTelemetryRecoverMiddlewareAndHostFailure(t *testing.T) {
	var captured []byte
	SetHostTransport(func(module string, frame []byte) ([]byte, error) {
		f, _ := ReadFrame(frame)
		captured, _ = FrameMetaJSON(f)
		return nil, errors.New("telemetry unavailable")
	})
	defer SetHostTransport(nil)

	h := TelemetryRecoverMiddleware(func(_ *Request) *Response {
		panic(errors.New("boom"))
	})
	resp := h(&Request{Method: "GET", Path: "/boom"})
	if resp == nil || resp.Status != 500 {
		t.Fatalf("expected 500 response, got %#v", resp)
	}
	if strings.Contains(string(resp.Body), "boom") {
		t.Fatalf("response leaked panic message: %s", string(resp.Body))
	}
	var meta map[string]any
	if err := json.Unmarshal(captured, &meta); err != nil {
		t.Fatalf("unmarshal captured: %v", err)
	}
	if meta["op"] != "captureError" || !strings.Contains(meta["stack"].(string), "TestTelemetryRecoverMiddlewareAndHostFailure") {
		t.Fatalf("expected original stack in captured panic, got %#v", meta)
	}
	_ = debug.Stack()
}
