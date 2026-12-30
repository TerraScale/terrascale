package ts

import (
	"encoding/json"
	"errors"
	"math"
	"reflect"
	"runtime/debug"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	TelemetryLevelError = "error"
	TelemetryLevelWarn  = "warn"

	MetricCount        = "count"
	MetricGauge        = "gauge"
	MetricDistribution = "distribution"

	maxTelemetryPerKind = 50
	maxCauseDepth       = 8
	maxTelemetryType    = 128
	maxTelemetryMessage = 4096
	maxTelemetryStack   = 16384
	maxTelemetryTags    = 20
	maxTelemetryTagKey  = 32
	maxTelemetryTagVal  = 64
	maxMetricTags       = 8
	maxTelemetryName    = 64
	maxFingerprintCount = 16
	maxFingerprintLen   = 128
	defaultTelemetrySrc = "/_ts/o.js"
)

type CaptureOptions struct {
	Level       string
	Fingerprint []string
	Tags        map[string]string
	Extra       map[string]any
	Type        string
	Stack       string
}

type TelemetryClient struct{}

var Telemetry = TelemetryClient{}

type telemetryCause struct {
	Type    string `json:"type"`
	Message string `json:"message"`
}

type captureReply struct {
	ID string `json:"id"`
}

var (
	telemetryMu     sync.Mutex
	telemetryTags   map[string]string
	telemetryErrors int
	telemetryEvents int
	telemetryMetric int
)

func ResetTelemetryScope() {
	telemetryMu.Lock()
	telemetryTags = nil
	telemetryErrors = 0
	telemetryEvents = 0
	telemetryMetric = 0
	telemetryMu.Unlock()
}

func SetTelemetryTag(key, value string) {
	defer func() { _ = recover() }()
	cleanKey := truncateString(strings.TrimSpace(key), maxTelemetryTagKey)
	if cleanKey == "" {
		return
	}
	cleanVal := truncateString(value, maxTelemetryTagVal)
	telemetryMu.Lock()
	defer telemetryMu.Unlock()
	if telemetryTags == nil {
		telemetryTags = make(map[string]string, 4)
	}
	if _, exists := telemetryTags[cleanKey]; !exists && len(telemetryTags) >= maxTelemetryTags {
		return
	}
	telemetryTags[cleanKey] = cleanVal
}

func SetTelemetryTags(tags map[string]string) {
	if len(tags) == 0 {
		return
	}
	for k, v := range tags {
		SetTelemetryTag(k, v)
	}
}

func CaptureError(err error, opts ...CaptureOptions) string {
	return Telemetry.CaptureError(err, opts...)
}

func CapturePanic(rec any, stack []byte, trigger string) string {
	return Telemetry.CapturePanic(rec, stack, trigger)
}

func Event(name string, properties map[string]any) {
	Telemetry.Event(name, properties)
}

func Metric(name, kind string, value float64, tags map[string]string) {
	Telemetry.Metric(name, kind, value, tags)
}

type AutoUpdateOptions struct {
	Idle, Every uint32
	Nonce       string
}

func AutoUpdateScript(req *Request, options ...AutoUpdateOptions) string {
	tag := `<script defer src="` + escapeHTMLAttr(strings.TrimRight(req.Mount, "/")) + `/_ts/u.js"`
	if len(options) > 0 {
		o := options[0]
		if o.Idle > 0 {
			tag += ` data-idle="` + strconv.FormatUint(uint64(o.Idle), 10) + `"`
		}
		if o.Every > 0 {
			tag += ` data-every="` + strconv.FormatUint(uint64(o.Every), 10) + `"`
		}
		if o.Nonce != "" {
			tag += ` nonce="` + escapeHTMLAttr(o.Nonce) + `"`
		}
	}
	return tag + "></script>"
}

func TelemetryScript() string {
	return `<script defer src="/_ts/o.js"></script>`
}

func TelemetryScriptWith(src, nonce string) string {
	cleanSrc := escapeHTMLAttr(safeTelemetrySrc(src))
	cleanNonce := strings.TrimSpace(nonce)
	if cleanNonce != "" {
		return `<script defer src="` + cleanSrc + `" nonce="` + escapeHTMLAttr(cleanNonce) + `"></script>`
	}
	return `<script defer src="` + cleanSrc + `"></script>`
}

func TelemetryRecoverMiddleware(next HandlerFunc) HandlerFunc {
	return func(req *Request) (resp *Response) {
		ResetTelemetryScope()
		defer func() {
			if rec := recover(); rec != nil {
				Telemetry.CapturePanic(rec, debug.Stack(), "http")
				resp = JSONError(500, CodeInternal, "internal error")
			}
		}()
		if next == nil {
			return JSONError(500, CodeInternal, "internal error")
		}
		return next(req)
	}
}

func (TelemetryClient) SetTag(key, value string) {
	SetTelemetryTag(key, value)
}

func (TelemetryClient) SetTags(tags map[string]string) {
	SetTelemetryTags(tags)
}

func (TelemetryClient) ScriptTag() string {
	return TelemetryScript()
}

func (TelemetryClient) ScriptTagWith(src, nonce string) string {
	return TelemetryScriptWith(src, nonce)
}

func (TelemetryClient) CaptureError(err error, opts ...CaptureOptions) (id string) {
	defer func() { _ = recover() }()
	if err == nil || !reserveTelemetrySlot(&telemetryErrors) {
		return ""
	}
	var opt CaptureOptions
	if len(opts) > 0 {
		opt = opts[0]
	}
	errType := strings.TrimSpace(opt.Type)
	if errType == "" {
		errType = errorTypeName(err)
	}
	errType = truncateString(errType, maxTelemetryType)
	message := truncateString(err.Error(), maxTelemetryMessage)
	stack := opt.Stack
	if stack == "" {
		stack = string(debug.Stack())
	}
	causes, causeStack := extractCauseChain(err)
	if causeStack != "" {
		if stack != "" {
			stack += "\n" + causeStack
		} else {
			stack = causeStack
		}
	}
	stack = truncateString(stack, maxTelemetryStack)
	level := opt.Level
	if level != TelemetryLevelWarn {
		level = TelemetryLevelError
	}
	meta := map[string]any{
		"op":      "captureError",
		"type":    errType,
		"message": message,
		"level":   level,
	}
	if stack != "" {
		meta["stack"] = stack
	}
	if len(opt.Fingerprint) > 0 {
		fpLen := len(opt.Fingerprint)
		if fpLen > maxFingerprintCount {
			fpLen = maxFingerprintCount
		}
		fp := make([]string, fpLen)
		for i := 0; i < fpLen; i++ {
			fp[i] = truncateString(opt.Fingerprint[i], maxFingerprintLen)
		}
		meta["fingerprint"] = fp
	}
	if merged := mergeTelemetryTags(opt.Tags, maxTelemetryTags); len(merged) > 0 {
		meta["tags"] = merged
	}
	extra := cloneExtra(opt.Extra)
	if len(causes) > 0 {
		if extra == nil {
			extra = make(map[string]any, 1)
		}
		extra["causes"] = causes
	}
	if len(extra) > 0 {
		meta["extra"] = extra
	}
	raw, _, callErr := callHostRaw(ModuleTelemetry, meta, nil)
	if callErr != nil || len(raw) == 0 {
		return ""
	}
	var reply captureReply
	if json.Unmarshal(raw, &reply) != nil {
		return ""
	}
	return reply.ID
}

func (TelemetryClient) CapturePanic(rec any, stack []byte, trigger string) (id string) {
	defer func() { _ = recover() }()
	if rec == nil || !reserveTelemetrySlot(&telemetryErrors) {
		return ""
	}
	errType := "panic"
	message := formatPanic(rec)
	var causes []telemetryCause
	var causeStack string
	if err, ok := rec.(error); ok {
		errType = errorTypeName(err)
		causes, causeStack = extractCauseChain(err)
	}
	stackStr := string(stack)
	if causeStack != "" {
		if stackStr != "" {
			stackStr += "\n" + causeStack
		} else {
			stackStr = causeStack
		}
	}
	extra := map[string]any{
		"unhandled": true,
		"panic":     true,
	}
	if trigger != "" {
		extra["trigger"] = trigger
	}
	if len(causes) > 0 {
		extra["causes"] = causes
	}
	meta := map[string]any{
		"op":      "captureError",
		"type":    truncateString(errType, maxTelemetryType),
		"message": truncateString(message, maxTelemetryMessage),
		"level":   TelemetryLevelError,
		"extra":   extra,
	}
	if trimmed := truncateString(stackStr, maxTelemetryStack); trimmed != "" {
		meta["stack"] = trimmed
	}
	if merged := mergeTelemetryTags(nil, maxTelemetryTags); len(merged) > 0 {
		meta["tags"] = merged
	}
	raw, _, callErr := callHostRaw(ModuleTelemetry, meta, nil)
	if callErr != nil || len(raw) == 0 {
		return ""
	}
	var reply captureReply
	if json.Unmarshal(raw, &reply) != nil {
		return ""
	}
	return reply.ID
}

func (TelemetryClient) Event(name string, properties map[string]any) {
	defer func() { _ = recover() }()
	clean := truncateString(strings.TrimSpace(name), maxTelemetryName)
	if clean == "" || !reserveTelemetrySlot(&telemetryEvents) {
		return
	}
	meta := map[string]any{
		"op":   "event",
		"name": clean,
	}
	if len(properties) > 0 {
		meta["properties"] = properties
	}
	_, _, _ = callHostRaw(ModuleTelemetry, meta, nil)
}

func (TelemetryClient) Metric(name, kind string, value float64, tags map[string]string) {
	defer func() { _ = recover() }()
	clean := truncateString(strings.ToLower(strings.TrimSpace(name)), maxTelemetryName)
	if clean == "" || math.IsNaN(value) || math.IsInf(value, 0) {
		return
	}
	if kind != MetricCount && kind != MetricGauge && kind != MetricDistribution {
		return
	}
	if kind == MetricCount && value < 0 {
		return
	}
	if !reserveTelemetrySlot(&telemetryMetric) {
		return
	}
	meta := map[string]any{
		"op":    "metric",
		"name":  clean,
		"kind":  kind,
		"value": value,
	}
	if merged := mergeTelemetryTags(tags, maxMetricTags); len(merged) > 0 {
		meta["tags"] = merged
	}
	_, _, _ = callHostRaw(ModuleTelemetry, meta, nil)
}

func (t TelemetryClient) Count(name string, value float64, tags map[string]string) {
	t.Metric(name, MetricCount, value, tags)
}

func (t TelemetryClient) Gauge(name string, value float64, tags map[string]string) {
	t.Metric(name, MetricGauge, value, tags)
}

func (t TelemetryClient) Distribution(name string, value float64, tags map[string]string) {
	t.Metric(name, MetricDistribution, value, tags)
}

func reserveTelemetrySlot(counter *int) bool {
	telemetryMu.Lock()
	defer telemetryMu.Unlock()
	if *counter >= maxTelemetryPerKind {
		return false
	}
	*counter++
	return true
}

func mergeTelemetryTags(overrides map[string]string, maxCount int) map[string]string {
	telemetryMu.Lock()
	baseLen := len(telemetryTags)
	if baseLen == 0 && len(overrides) == 0 {
		telemetryMu.Unlock()
		return nil
	}
	merged := make(map[string]string, baseLen+len(overrides))
	for k, v := range telemetryTags {
		if len(merged) >= maxCount {
			break
		}
		merged[k] = v
	}
	telemetryMu.Unlock()
	for k, v := range overrides {
		cleanKey := truncateString(strings.TrimSpace(k), maxTelemetryTagKey)
		if cleanKey == "" {
			continue
		}
		if _, exists := merged[cleanKey]; !exists && len(merged) >= maxCount {
			break
		}
		merged[cleanKey] = truncateString(v, maxTelemetryTagVal)
	}
	if len(merged) == 0 {
		return nil
	}
	return merged
}

func errorTypeName(err error) string {
	t := reflect.TypeOf(err)
	if t == nil {
		return "error"
	}
	return t.String()
}

func extractCauseChain(err error) ([]telemetryCause, string) {
	var causes []telemetryCause
	var sb strings.Builder
	seen := make(map[any]bool, 4)
	if rt := reflect.TypeOf(err); rt != nil && rt.Comparable() {
		seen[err] = true
	}
	queue := unwrapErrors(err)
	for len(queue) > 0 && len(causes) < maxCauseDepth {
		curr := queue[0]
		queue = queue[1:]
		if curr == nil {
			continue
		}
		if rt := reflect.TypeOf(curr); rt != nil && rt.Comparable() {
			if seen[curr] {
				continue
			}
			seen[curr] = true
		}
		cType := truncateString(errorTypeName(curr), maxTelemetryType)
		cMsg := truncateString(curr.Error(), maxTelemetryMessage)
		causes = append(causes, telemetryCause{Type: cType, Message: cMsg})
		if sb.Len() > 0 {
			sb.WriteByte('\n')
		}
		sb.WriteString("Caused by: ")
		sb.WriteString(cType)
		sb.WriteString(": ")
		sb.WriteString(cMsg)
		queue = append(queue, unwrapErrors(curr)...)
	}
	return causes, sb.String()
}

func unwrapErrors(err error) []error {
	if multi, ok := err.(interface{ Unwrap() []error }); ok {
		return multi.Unwrap()
	}
	if single := errors.Unwrap(err); single != nil {
		return []error{single}
	}
	return nil
}

func cloneExtra(src map[string]any) map[string]any {
	if len(src) == 0 {
		return nil
	}
	out := make(map[string]any, len(src))
	for k, v := range src {
		out[k] = v
	}
	return out
}

func safeTelemetrySrc(src string) string {
	trimmed := strings.TrimSpace(src)
	if trimmed == "" {
		return defaultTelemetrySrc
	}
	if strings.HasPrefix(trimmed, "/") && !strings.HasPrefix(trimmed, "//") {
		return trimmed
	}
	if strings.HasPrefix(trimmed, "https://") {
		return trimmed
	}
	return defaultTelemetrySrc
}

func escapeHTMLAttr(s string) string {
	var sb strings.Builder
	sb.Grow(len(s))
	for i := 0; i < len(s); i++ {
		switch s[i] {
		case '&':
			sb.WriteString("&amp;")
		case '<':
			sb.WriteString("&lt;")
		case '>':
			sb.WriteString("&gt;")
		case '"':
			sb.WriteString("&quot;")
		case '\'':
			sb.WriteString("&#39;")
		default:
			sb.WriteByte(s[i])
		}
	}
	return sb.String()
}

func truncateString(s string, maxBytes int) string {
	if len(s) <= maxBytes {
		return s
	}
	n := maxBytes
	for n > 0 && (s[n]&0xC0) == 0x80 {
		n--
	}
	return s[:n]
}

func (t TelemetryClient) Span(name string) func() {
	return t.SpanWithError(name, nil)
}

func (t TelemetryClient) SpanWithError(name string, err *error) func() {
	start := time.Now()
	return func() {
		defer func() { _ = recover() }()
		us := time.Since(start).Microseconds()
		meta := map[string]any{"op": "span", "name": name, "startAgoUs": us, "durationUs": us}
		if err != nil && *err != nil {
			meta["attributes"] = map[string]string{"error": "true"}
		}
		_, _, _ = callHostRaw(ModuleTelemetry, meta, nil)
	}
}

var traceDatabase atomic.Bool

func (TelemetryClient) TraceDatabase(enabled bool) { traceDatabase.Store(enabled) }
