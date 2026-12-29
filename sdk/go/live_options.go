package terrascale

import (
	"context"
	"math/rand/v2"
	"net/http"
	"strconv"
	"time"
)

const (
	DefaultLiveDebounce         = 16 * time.Millisecond
	DefaultLiveReconnectDelay   = time.Second
	DefaultLiveMaxBackoff       = 30 * time.Second
	DefaultSettleTimeout        = 30 * time.Second
	DefaultLiveCacheGrace       = 300 * time.Millisecond
	DefaultMaxQueriesPerSession = 16
	liveShutdownRetry           = 5 * time.Second
	liveAcceptEventStream       = "text/event-stream"
)

type LiveSessionOptions struct {
	Context              context.Context
	Headers              http.Header
	Debounce             time.Duration
	ReconnectDelay       time.Duration
	MaxReconnectDelay    time.Duration
	MaxReconnectAttempts *int
	IdleTimeout          time.Duration
	VerifyDigests        *bool
	SettleTimeout        time.Duration
	MaxQueries           int
	MaxEventBytes        int
	OnListenerPanic      func(any)
}

type LiveNameOptions struct {
	Name string
}

type LiveQueryOptions struct {
	Name    string
	Where   *FilterNode
	Sort    []SortSpec
	Include []IncludeSpec
	Select  []string
	Limit   *int
	Total   bool
}

type LiveDocOptions struct {
	Name    string
	Include []IncludeSpec
	Select  []string
}

type LiveSearchOptions struct {
	Name         string
	Where        *FilterNode
	Limit        *int
	Include      []IncludeSpec
	Select       []string
	IncludeTotal *bool
}

type LiveAggregateOptions struct {
	Name    string
	Where   *FilterNode
	GroupBy []string
	Metrics []AggregateMetric
	Having  *FilterNode
	Sort    []SortSpec
	Limit   *int
	Cursor  string
	Numbers AggregateNumbers
	Explain bool
	Groups  []AggregateGroup
}

type liveConfig struct {
	ctx           context.Context
	headers       http.Header
	debounce      time.Duration
	baseDelay     time.Duration
	maxDelay      time.Duration
	maxAttempts   int
	idle          time.Duration
	verify        bool
	settleTimeout time.Duration
	maxQueries    int
	maxEvent      int
	invalid       *SdkError
	onPanic       func(any)
}

func liveDuration(v, fallback time.Duration) time.Duration {
	switch {
	case v == 0:
		return fallback
	case v < 0:
		return 0
	}
	return v
}

func resolveLiveConfig(opts *LiveSessionOptions) liveConfig {
	cfg := liveConfig{
		debounce:      DefaultLiveDebounce,
		baseDelay:     DefaultLiveReconnectDelay,
		maxDelay:      DefaultLiveMaxBackoff,
		maxAttempts:   -1,
		idle:          DefaultIdleTimeout,
		verify:        true,
		settleTimeout: DefaultSettleTimeout,
		maxQueries:    DefaultMaxQueriesPerSession,
		maxEvent:      DefaultMaxEventBytes,
	}
	if opts == nil {
		return cfg
	}
	cfg.ctx = opts.Context
	if len(opts.Headers) > 0 {
		cfg.headers = opts.Headers.Clone()
	}
	cfg.debounce = liveDuration(opts.Debounce, DefaultLiveDebounce)
	cfg.baseDelay = liveDuration(opts.ReconnectDelay, DefaultLiveReconnectDelay)
	cfg.maxDelay = liveDuration(opts.MaxReconnectDelay, DefaultLiveMaxBackoff)
	if opts.MaxReconnectAttempts != nil {
		cfg.maxAttempts = max(*opts.MaxReconnectAttempts, 0)
	}
	if opts.IdleTimeout < 0 {
		cfg.idle = 0
	} else if opts.IdleTimeout > 0 {
		cfg.idle = opts.IdleTimeout
	}
	cfg.verify = opts.VerifyDigests == nil || *opts.VerifyDigests
	cfg.settleTimeout = liveDuration(opts.SettleTimeout, DefaultSettleTimeout)
	if opts.MaxQueries > 0 {
		cfg.maxQueries = opts.MaxQueries
	}
	if opts.MaxEventBytes != 0 {
		cfg.maxEvent = opts.MaxEventBytes
		cfg.invalid = checkMaxEventBytes(opts.MaxEventBytes, "LiveSessionOptions.MaxEventBytes")
	}
	cfg.onPanic = opts.OnListenerPanic
	return cfg
}

func (c *liveConfig) attemptsExhausted(attempts int) bool {
	return c.maxAttempts >= 0 && attempts >= c.maxAttempts
}

func (c *liveConfig) backoff(err *SdkError, attempts int, base time.Duration) time.Duration {
	limit := c.maxDelay
	if err != nil && err.HasRetryAfter && err.RetryAfterSeconds > 0 {
		if int64(err.RetryAfterSeconds) >= int64(limit/time.Second) {
			return limit
		}
		return min(time.Duration(err.RetryAfterSeconds)*time.Second, limit)
	}
	return streamBackoff(attempts, base, limit)
}

func streamBackoff(attempts int, base, limit time.Duration) time.Duration {
	if base <= 0 || limit <= 0 {
		return 0
	}
	shift := min(attempts, 16)
	d := limit
	if base <= limit>>shift {
		d = min(base<<shift, limit)
	}
	return time.Duration(rand.Int64N(int64(d) + 1))
}

func liveSleep(ctx context.Context, d time.Duration) {
	if d <= 0 {
		return
	}
	timer := time.NewTimer(d)
	defer timer.Stop()
	select {
	case <-ctx.Done():
	case <-timer.C:
	}
}

func liveInvalidInput(message string) *SdkError {
	return validationError(message)
}

func liveWireError(e liveWireFailure, data string) *SdkError {
	err := NewSdkError(KindHTTP, e.Code, e.Message, 0, nil)
	err.wire, err.wireRetryable = true, e.Retryable
	if data != "" {
		err.Body = []byte(data)
	}
	return err
}

func liveIdleError(idle time.Duration) *SdkError {
	return NewSdkError(KindTimeout, CodeIdleTimeout, "No data or heartbeat received on the live stream for "+strconv.FormatInt(idle.Milliseconds(), 10)+"ms.", 0, nil)
}

func liveEventTooLargeError(limit int) *SdkError {
	return eventTooLargeError(limit, "LiveSessionOptions.MaxEventBytes")
}

func liveDigestError(name string) *SdkError {
	return NewSdkError(KindParse, CodeDigestMismatch, "The live query "+name+" diverged from the server digest; it is being resynced.", 0, nil)
}

func liveSettleError(timeout time.Duration) *SdkError {
	err := NewSdkError(KindTimeout, CodeSettleTimeout, "The write was not confirmed by the live stream within "+timeout.String()+"; its outcome is unknown.", 0, nil)
	err.OutcomeUnknown = true
	return err
}

func liveCapacityError(limit int) *SdkError {
	return liveInvalidInput("A live session supports at most " + strconv.Itoa(limit) + " queries.")
}

func liveIncludes(include []IncludeSpec) []IncludeSpec {
	if len(include) == 0 {
		return nil
	}
	out := make([]IncludeSpec, len(include))
	for i := range include {
		out[i] = cloneInclude(&include[i], true)
	}
	return out
}

func liveSelect(sel []string) []string {
	if len(sel) == 0 {
		return nil
	}
	out := make([]string, len(sel))
	copy(out, sel)
	return out
}

func liveQueryInput(collection string, opts *LiveQueryOptions) LiveQueryInput {
	in := LiveQueryInput{Collection: collection, Total: Bool(opts != nil && opts.Total)}
	if opts == nil {
		return in
	}
	in.Where = cloneFilterPtr(opts.Where)
	if len(opts.Sort) > 0 {
		in.Sort = normalizeSorts(opts.Sort)
	}
	in.Include = liveIncludes(opts.Include)
	in.Select = liveSelect(opts.Select)
	if opts.Limit != nil {
		in.Limit = Int(*opts.Limit)
	}
	return in
}

func liveRequestInput(collection string, req *QueryRequest) (LiveQueryInput, *SdkError) {
	if (req.Offset != nil && *req.Offset > 0) || req.Cursor != "" {
		return LiveQueryInput{}, liveInvalidInput("Live queries do not support offset or cursor paging; use limit instead.")
	}
	if len(req.SelectExprs) > 0 {
		return LiveQueryInput{}, liveInvalidInput("Live queries do not support computed select values.")
	}
	for i := range req.Sort {
		if req.Sort[i].Expr != nil {
			return LiveQueryInput{}, liveInvalidInput("Live queries do not support computed sort expressions.")
		}
	}
	in := LiveQueryInput{Collection: collection, Where: cloneFilterPtr(req.Where), Total: Bool(req.IncludeTotal != nil && *req.IncludeTotal)}
	if req.Sort != nil {
		in.Sort = make([]SortSpec, len(req.Sort))
		copy(in.Sort, req.Sort)
	}
	if req.Include != nil {
		in.Include = make([]IncludeSpec, len(req.Include))
		for i := range req.Include {
			in.Include[i] = cloneInclude(&req.Include[i], false)
		}
	}
	if req.Select != nil {
		in.Select = make([]string, len(req.Select))
		copy(in.Select, req.Select)
	}
	if req.Limit != nil {
		in.Limit = Int(*req.Limit)
	}
	return in, nil
}

func liveDocInput(collection, id string, opts *LiveDocOptions) LiveQueryInput {
	in := LiveQueryInput{Collection: collection, ID: id}
	if opts != nil {
		in.Include = liveIncludes(opts.Include)
		in.Select = liveSelect(opts.Select)
	}
	return in
}

func liveSearchInput(collection, query string, opts *LiveSearchOptions) LiveQueryInput {
	search := &SearchRequest{Query: query}
	if opts != nil {
		if opts.Limit != nil {
			search.Limit = Int(*opts.Limit)
		}
		if opts.IncludeTotal != nil {
			search.IncludeTotal = Bool(*opts.IncludeTotal)
		}
		search.Where = cloneFilterPtr(opts.Where)
		search.Include = liveIncludes(opts.Include)
		search.Select = liveSelect(opts.Select)
	}
	return LiveQueryInput{Collection: collection, Search: search}
}

func liveAggregateRequest(opts *LiveAggregateOptions) (*AggregateRequest, *SdkError) {
	if len(opts.Groups) > 0 {
		return nil, liveInvalidInput("Live aggregate queries do not support Groups.")
	}
	req := &AggregateRequest{
		Where:   cloneFilterPtr(opts.Where),
		Having:  cloneFilterPtr(opts.Having),
		Cursor:  opts.Cursor,
		Numbers: opts.Numbers,
		Explain: opts.Explain,
	}
	if opts.GroupBy != nil {
		req.GroupBy = make([]string, len(opts.GroupBy))
		copy(req.GroupBy, opts.GroupBy)
	}
	if opts.Metrics != nil {
		req.Metrics = make([]AggregateMetric, len(opts.Metrics))
		for i, m := range opts.Metrics {
			req.Metrics[i] = Metric(m.As, m.Function, m.Field)
			req.Metrics[i].Expr = cloneExprPtr(m.Expr)
		}
	}
	if len(opts.Sort) > 0 {
		req.Sort = normalizeSorts(opts.Sort)
	}
	if opts.Limit != nil {
		req.Limit = Int(*opts.Limit)
	}
	return req, nil
}
