package terrascale

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"iter"
	"math"
	"net/http"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const DefaultIdleTimeout = 60 * time.Second

const (
	rtDefaultReconnectDelay = time.Second
	rtMaxBackoff            = 30 * time.Second
	rtAcceptEventStream     = "text/event-stream"
)

type SubscribeOptions struct {
	LastEventID          string
	AfterSeq             *int64
	Events               []ChangeEventType
	DocumentID           string
	Reconnect            *bool
	ReconnectDelay       time.Duration
	MaxReconnectAttempts *int
	IdleTimeout          time.Duration
	Headers              http.Header
	Resync               *bool
	MaxEventBytes        int
}

type CollectionSubscription[T any] struct {
	t           *transport
	parent      context.Context
	path        string
	afterSeq    string
	events      string
	documentID  string
	headers     http.Header
	resumable   bool
	reconnect   bool
	maxAttempts int
	idle        time.Duration
	delay       time.Duration
	resync      bool
	reauthed    bool
	tooLarge    bool
	maxEvent    int
	resynced    *CollectionChangeEvent[T]
	started     atomic.Bool
	mu          sync.Mutex
	cancel      context.CancelFunc
	closed      bool
	lastEventID string
	err         *SdkError
}

type rtAction int

const (
	rtBreak rtAction = iota
	rtRetry
	rtStopped
)

func subscribeTo[T any](ctx context.Context, t *transport, path string, opts *SubscribeOptions, collectionScoped bool) (*CollectionSubscription[T], error) {
	if opts != nil && opts.MaxEventBytes != 0 {
		if err := checkMaxEventBytes(opts.MaxEventBytes, "SubscribeOptions.MaxEventBytes"); err != nil {
			return nil, err
		}
	}
	if ctx == nil {
		ctx = context.Background()
	}
	s := &CollectionSubscription[T]{
		t:           t,
		parent:      ctx,
		path:        path,
		resumable:   collectionScoped,
		reconnect:   true,
		resync:      true,
		maxAttempts: -1,
		idle:        DefaultIdleTimeout,
		delay:       rtDefaultReconnectDelay,
		maxEvent:    DefaultMaxEventBytes,
	}
	if opts == nil {
		return s, nil
	}
	s.lastEventID = opts.LastEventID
	if opts.MaxEventBytes != 0 {
		s.maxEvent = opts.MaxEventBytes
	}
	if opts.Resync != nil {
		s.resync = *opts.Resync
	}
	if opts.AfterSeq != nil {
		s.afterSeq = strconv.FormatInt(*opts.AfterSeq, 10)
	}
	s.events = rtJoinEvents(opts.Events)
	s.documentID = opts.DocumentID
	if opts.Reconnect != nil {
		s.reconnect = *opts.Reconnect
	}
	switch {
	case opts.ReconnectDelay > 0:
		s.delay = opts.ReconnectDelay
	case opts.ReconnectDelay < 0:
		s.delay = 0
	}
	if opts.MaxReconnectAttempts != nil {
		s.maxAttempts = max(*opts.MaxReconnectAttempts, 0)
	}
	switch {
	case opts.IdleTimeout > 0:
		s.idle = opts.IdleTimeout
	case opts.IdleTimeout < 0:
		s.idle = 0
	}
	if len(opts.Headers) > 0 {
		s.headers = make(http.Header, len(opts.Headers)+1)
		for name, values := range opts.Headers {
			s.headers[http.CanonicalHeaderKey(name)] = append([]string(nil), values...)
		}
	}
	return s, nil
}

func rtJoinEvents(events []ChangeEventType) string {
	switch len(events) {
	case 0:
		return ""
	case 1:
		return string(events[0])
	}
	var b strings.Builder
	for i, e := range events {
		if i > 0 {
			b.WriteByte(',')
		}
		b.WriteString(string(e))
	}
	return b.String()
}

func (s *CollectionSubscription[T]) LastEventID() string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.lastEventID
}

func (s *CollectionSubscription[T]) Err() error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.err == nil {
		return nil
	}
	return s.err
}

func (s *CollectionSubscription[T]) Closed() bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.closed
}

func (s *CollectionSubscription[T]) Close() {
	s.mu.Lock()
	s.closed = true
	cancel := s.cancel
	s.mu.Unlock()
	if cancel != nil {
		cancel()
	}
}

func (s *CollectionSubscription[T]) setLastEventID(id string) {
	s.mu.Lock()
	s.lastEventID = id
	s.mu.Unlock()
}

func (s *CollectionSubscription[T]) setErr(err *SdkError) {
	s.mu.Lock()
	s.err = err
	s.mu.Unlock()
}

func (s *CollectionSubscription[T]) Events() iter.Seq2[CollectionChangeEvent[T], error] {
	return func(yield func(CollectionChangeEvent[T], error) bool) {
		if !s.started.CompareAndSwap(false, true) {
			yield(CollectionChangeEvent[T]{}, invalidRequestError("A collection subscription can only be iterated once.", nil))
			return
		}
		s.mu.Lock()
		if s.closed {
			s.mu.Unlock()
			return
		}
		ctx, cancel := context.WithCancel(s.parent)
		s.cancel = cancel
		s.mu.Unlock()
		defer s.finish(cancel)
		if !s.run(ctx, yield) || ctx.Err() != nil {
			return
		}
		s.mu.Lock()
		err := s.err
		s.mu.Unlock()
		if err != nil {
			yield(CollectionChangeEvent[T]{}, err)
		}
	}
}

func (s *CollectionSubscription[T]) finish(cancel context.CancelFunc) {
	s.mu.Lock()
	s.closed = true
	s.mu.Unlock()
	cancel()
}

func (s *CollectionSubscription[T]) run(ctx context.Context, yield func(CollectionChangeEvent[T], error) bool) bool {
	delay := s.delay
	attempts := 0
	var parser sseParser
	for ctx.Err() == nil {
		action, wait := s.attempt(ctx, &parser, &delay, &attempts, yield)
		switch action {
		case rtStopped:
			return false
		case rtBreak:
			return true
		}
		rtSleep(ctx, wait)
	}
	return true
}

func (s *CollectionSubscription[T]) open(ctx context.Context) (*http.Response, error) {
	c := call{method: http.MethodGet, path: s.path, accept: rtAcceptEventStream, headers: s.headers}
	last := s.LastEventID()
	resume := s.resumable && last != ""
	if resume {
		h := make(http.Header, len(s.headers)+1)
		for name, values := range s.headers {
			h[name] = values
		}
		h[canonLastEventID] = []string{last}
		c.headers = h
	}
	var q queryParams
	if s.resumable && !resume {
		q.add("afterSeq", s.afterSeq)
	}
	q.add("events", s.events)
	q.add("documentId", s.documentID)
	q.add("maxEventBytes", strconv.Itoa(s.maxEvent))
	c.query = &q
	return s.t.stream(ctx, &c)
}

func (s *CollectionSubscription[T]) attempt(ctx context.Context, parser *sseParser, delay *time.Duration, attempts *int, yield func(CollectionChangeEvent[T], error) bool) (rtAction, time.Duration) {
	connCtx, connCancel := context.WithCancel(ctx)
	defer connCancel()
	resp, err := s.open(connCtx)
	if err != nil {
		if ctx.Err() != nil {
			return rtBreak, 0
		}
		sdkErr := rtSdkError(err)
		s.setErr(sdkErr)
		if !s.reconnect || s.exhausted(*attempts) || !streamReconnectable(sdkErr) {
			return rtBreak, 0
		}
		wait := rtBackoff(sdkErr, *attempts, *delay)
		*attempts++
		return rtRetry, wait
	}
	defer resp.Body.Close()
	if rtNullBody(resp) {
		s.setErr(NewSdkError(KindParse, CodeInvalidEventStream, "The event stream response had no body.", resp.StatusCode, nil))
		return rtBreak, 0
	}
	if !s.tooLarge {
		s.setErr(nil)
		*attempts = 0
	}
	if change := s.resynced; change != nil {
		s.resynced = nil
		if !yield(*change, nil) {
			return rtStopped, 0
		}
	}
	parser.Reset()
	parser.lazy = true
	parser.maxLength = s.maxEvent
	guard := newSSEIdleGuard(s.idle, connCancel)
	defer guard.disarm()
	terminal := false
	stopped := false
	overflowed := false
	var drop *SdkError
	var strings rtStrings
	lastID := s.LastEventID()
	pumpErr := pumpSSE(ctx, resp.Body, parser, guard, func(ev sseEvent) bool {
		if ev.HasRetry {
			*delay = ev.Retry
		}
		if ev.HasID && ev.ID != "" && ev.ID != lastID {
			lastID = ev.ID
			s.setLastEventID(ev.ID)
		}
		switch ev.Event {
		case "shutdown", "revoked", "closed":
			ev.Data = parser.eventText(&ev)
		}
		if term, ok := rtToTermination(ev); ok {
			if term.lastEventID != "" {
				lastID = term.lastEventID
				s.setLastEventID(term.lastEventID)
			}
			drop = rtTerminationError(term)
			terminal = term.event != "shutdown"
			return false
		}
		change, ok, docErr := toChangeEventData[T](ev, parser.eventData(&ev), lastID, &strings)
		if !ok {
			return true
		}
		if change.EventType == EventOverflow {
			if !s.resync || !s.reconnect || s.maxAttempts == 0 {
				if change.EventID != "" {
					lastID = change.EventID
					s.setLastEventID(change.EventID)
				}
				terminal = true
				if !yield(change, docErr) {
					stopped = true
				}
				return false
			}
			overflowed = true
			s.resynced = &change
			return false
		}
		s.reauthed = false
		if s.tooLarge {
			s.tooLarge = false
			s.setErr(nil)
			*attempts = 0
		}
		if !yield(change, docErr) {
			stopped = true
			return false
		}
		return true
	})
	if stopped {
		return rtStopped, 0
	}
	if ctx.Err() != nil {
		return rtBreak, 0
	}
	if overflowed {
		s.afterSeq = ""
		s.setLastEventID("")
		s.setErr(NewSdkError(KindNetwork, string(EventOverflow), "The server could not resume the event stream ("+s.resynced.OverflowReason+"); reopening from the current position.", 0, nil))
		if s.exhausted(*attempts) {
			return rtBreak, 0
		}
		wait := rtBackoff(nil, *attempts, *delay)
		*attempts++
		return rtRetry, wait
	}
	if terminal {
		s.setErr(drop)
		if drop != nil && drop.Status == http.StatusUnauthorized && !s.reauthed && s.t.refreshToken(ctx) {
			s.reauthed = true
			return rtRetry, 0
		}
		return rtBreak, 0
	}
	if errors.Is(pumpErr, errSSEOverflow) {
		s.tooLarge = true
		drop = eventTooLargeError(parser.limit(), "SubscribeOptions.MaxEventBytes")
	}
	if drop == nil {
		switch {
		case errors.Is(pumpErr, errSSEIdle):
			drop = rtIdleError(s.idle)
		case pumpErr == nil || pumpErr == io.EOF:
			drop = NewSdkError(KindNetwork, CodeStreamEnded, "The event stream ended.", 0, nil)
		default:
			drop = rtSdkError(pumpErr)
		}
	}
	s.setErr(drop)
	if !s.reconnect || s.exhausted(*attempts) {
		return rtBreak, 0
	}
	wait := rtBackoff(nil, *attempts, *delay)
	*attempts++
	return rtRetry, wait
}

func (s *CollectionSubscription[T]) exhausted(attempts int) bool {
	return s.maxAttempts >= 0 && attempts >= s.maxAttempts
}

func rtNullBody(resp *http.Response) bool {
	switch resp.StatusCode {
	case http.StatusNoContent, http.StatusResetContent, http.StatusNotModified:
		return true
	}
	if resp.Body == nil || resp.Body == http.NoBody {
		return true
	}
	if sb, ok := resp.Body.(*streamBody); ok && sb.ReadCloser == http.NoBody {
		return true
	}
	return false
}

func rtSdkError(err error) *SdkError {
	if sdkErr, ok := AsSdkError(err); ok {
		return sdkErr
	}
	return networkError(err)
}

func rtIdleError(idle time.Duration) *SdkError {
	return NewSdkError(KindTimeout, CodeIdleTimeout, "No data or heartbeat received on the event stream for "+strconv.FormatInt(idle.Milliseconds(), 10)+"ms.", 0, nil)
}

func rtBackoff(err *SdkError, attempts int, base time.Duration) time.Duration {
	if err != nil && err.HasRetryAfter && err.RetryAfterSeconds > 0 {
		if int64(err.RetryAfterSeconds) >= int64(rtMaxBackoff/time.Second) {
			return rtMaxBackoff
		}
		return time.Duration(err.RetryAfterSeconds) * time.Second
	}
	return streamBackoff(attempts, base, rtMaxBackoff)
}

func rtSleep(ctx context.Context, d time.Duration) {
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

type rtTermination struct {
	event       string
	reason      string
	lastEventID string
}

type rtTerminationBody struct {
	Reason      string `json:"reason"`
	LastEventID string `json:"lastEventId"`
}

func rtToTermination(ev sseEvent) (rtTermination, bool) {
	switch ev.Event {
	case "shutdown", "revoked", "closed":
	default:
		return rtTermination{}, false
	}
	var body rtTerminationBody
	rtDecodeObject([]byte(ev.Data), &body)
	reason := body.Reason
	if reason == "" {
		reason = ev.Event
	}
	return rtTermination{event: ev.Event, reason: reason, lastEventID: body.LastEventID}, true
}

func rtTerminationError(term rtTermination) *SdkError {
	switch term.event {
	case "shutdown":
		return NewSdkError(KindNetwork, CodeServerShuttingDown, "The server is shutting down ("+term.reason+").", 0, nil)
	case "revoked":
		return NewSdkError(KindHTTP, term.reason, "The event stream was revoked ("+term.reason+").", 401, nil)
	}
	return NewSdkError(KindHTTP, term.reason, "The event stream was closed ("+term.reason+").", 404, nil)
}

func rtDecodeObject(data []byte, v any) (bool, error) {
	if firstJSONByte(data) != '{' {
		return false, nil
	}
	err := unmarshalExact(data, v)
	if err == nil {
		return true, nil
	}
	var syntaxErr *json.SyntaxError
	if errors.As(err, &syntaxErr) {
		return false, nil
	}
	return true, err
}

type parsedEventID struct {
	NodeID       string
	RestoreEpoch int64
	Seq          string
	HLC          string
}

func parseEventID(eventID string) (parsedEventID, bool) {
	text := eventID
	if n := len(text); n == 0 || text[0] <= ' ' || text[0] >= 0x7f || text[n-1] <= ' ' || text[n-1] >= 0x7f {
		text = strings.TrimFunc(eventID, rtIsJSSpace)
	}
	c3 := strings.LastIndexByte(text, ':')
	if c3 < 0 {
		if !rtDigits(text) {
			return parsedEventID{}, false
		}
		return parsedEventID{Seq: text}, true
	}
	c2 := strings.LastIndexByte(text[:c3], ':')
	if c2 < 0 {
		seq, hlc := text[:c3], text[c3+1:]
		if !rtDigits(seq) || !rtDigits(hlc) {
			return parsedEventID{}, false
		}
		return parsedEventID{Seq: seq, HLC: hlc}, true
	}
	c1 := strings.LastIndexByte(text[:c2], ':')
	if c1 < 0 {
		return parsedEventID{}, false
	}
	nodeID, epoch, seq, hlc := text[:c1], text[c1+1:c2], text[c2+1:c3], text[c3+1:]
	if nodeID == "" || !rtDigits(epoch) || !rtDigits(seq) || !rtDigits(hlc) {
		return parsedEventID{}, false
	}
	return parsedEventID{NodeID: nodeID, RestoreEpoch: rtParseInt(epoch), Seq: seq, HLC: hlc}, true
}

func rtIsJSSpace(r rune) bool {
	switch r {
	case ' ', '\t', '\n', '\v', '\f', '\r':
		return true
	}
	return r > 0x7f && isUnicodeSpace(r)
}

func rtDigits(s string) bool {
	if s == "" {
		return false
	}
	for i := 0; i < len(s); i++ {
		if s[i] < '0' || s[i] > '9' {
			return false
		}
	}
	return true
}

func rtParseInt(s string) int64 {
	if n, err := strconv.ParseInt(s, 10, 64); err == nil {
		return n
	}
	f, err := strconv.ParseFloat(s, 64)
	if err != nil || math.IsNaN(f) {
		return 0
	}
	if f >= math.MaxInt64 {
		return math.MaxInt64
	}
	if f <= math.MinInt64 {
		return math.MinInt64
	}
	return int64(f)
}

type rtWireEvent[T any] struct {
	EventType   string          `json:"eventType"`
	LastEventID string          `json:"lastEventId"`
	Seq         json.RawMessage `json:"seq"`
	HLC         json.RawMessage `json:"hlc"`
	OpID        string          `json:"opId"`
	OriginNode  string          `json:"originNode"`
	Database    string          `json:"database"`
	Collection  string          `json:"collection"`
	DocumentID  string          `json:"documentId"`
	Document    *T              `json:"document"`
	Timestamp   string          `json:"timestamp"`
	Reason      string          `json:"reason"`
	Omitted     string          `json:"documentOmitted"`
}

func toChangeEventData[T any](ev sseEvent, data []byte, fallbackID string, cache *rtStrings) (CollectionChangeEvent[T], bool, error) {
	if isBlankJSON(data) {
		return CollectionChangeEvent[T]{}, false, nil
	}
	var w rtWireEvent[T]
	var decodeErr error
	if !rtFastWireEvent(data, &w, cache) {
		w = rtWireEvent[T]{}
		var ok bool
		if ok, decodeErr = rtDecodeObject(data, &w); !ok {
			return CollectionChangeEvent[T]{}, false, nil
		}
	}
	var docErr error
	if decodeErr != nil {
		var typeErr *json.UnmarshalTypeError
		if !errors.As(decodeErr, &typeErr) || typeErr.Field == "document" || strings.HasPrefix(typeErr.Field, "document.") {
			docErr = NewSdkError(KindParse, CodeInvalidJSON, "Failed to decode the change event document: "+decodeErr.Error(), 0, decodeErr)
		}
	}
	eventType := ev.Event
	if eventType == "" || eventType == "message" {
		eventType = w.EventType
	}
	overflow := eventType == string(EventOverflow)
	var eventID string
	switch {
	case overflow && w.LastEventID != "":
		eventID = w.LastEventID
	case ev.HasID:
		eventID = ev.ID
	default:
		eventID = fallbackID
	}
	parsed, parsedOK := parseEventID(eventID)
	var seq int64
	switch {
	case len(w.Seq) > 0 && (w.Seq[0] == '-' || (w.Seq[0] >= '0' && w.Seq[0] <= '9')):
		seq = rtParseInt(string(w.Seq))
	case parsedOK:
		seq = rtParseInt(parsed.Seq)
	}
	hlc := parsed.HLC
	if !parsedOK || hlc == "" {
		hlc = rtExactHLC(data, w.HLC)
	}
	if eventType == "" {
		eventType = "message"
	}
	change := CollectionChangeEvent[T]{
		EventID:         eventID,
		Seq:             seq,
		HLC:             hlc,
		OpID:            w.OpID,
		OriginNode:      w.OriginNode,
		EventType:       ChangeEventType(eventType),
		Database:        w.Database,
		Collection:      w.Collection,
		DocumentID:      w.DocumentID,
		Document:        w.Document,
		Timestamp:       w.Timestamp,
		DocumentOmitted: w.Omitted,
	}
	if overflow {
		change.OverflowReason = w.Reason
	}
	return change, true, docErr
}

func rtExactHLC(data []byte, raw json.RawMessage) string {
	if hlc, ok := rtTopLevelHLC(data); ok {
		return hlc
	}
	if len(raw) == 0 {
		return "0"
	}
	switch raw[0] {
	case 'n':
		return "0"
	case '"':
		return rawString(raw)
	case '{', '[':
		return ""
	}
	return string(raw)
}

func rtTopLevelHLC(data []byte) (string, bool) {
	depth := 0
	for i := 0; i < len(data); {
		switch data[i] {
		case '"':
			end := rtSkipString(data, i)
			if end < 0 {
				return "", false
			}
			if depth == 1 && end-i == 5 && data[i+1] == 'h' && data[i+2] == 'l' && data[i+3] == 'c' {
				colon := rtSkipSpace(data, end)
				if colon < len(data) && data[colon] == ':' {
					return rtHLCValue(data, rtSkipSpace(data, colon+1))
				}
			}
			i = end
			continue
		case '{', '[':
			depth++
		case '}', ']':
			depth--
		}
		i++
	}
	return "", false
}

func rtSkipString(data []byte, from int) int {
	for i := from + 1; i < len(data); i++ {
		switch data[i] {
		case '\\':
			i++
		case '"':
			return i + 1
		}
	}
	return -1
}

func rtHLCValue(data []byte, at int) (string, bool) {
	quoted := at < len(data) && data[at] == '"'
	start := at
	if quoted {
		start++
	}
	end := rtDigitsEnd(data, start)
	if end == start || (quoted && (end >= len(data) || data[end] != '"')) {
		return "", false
	}
	return string(data[start:end]), true
}

func rtSkipSpace(data []byte, i int) int {
	for i < len(data) {
		switch data[i] {
		case ' ', '\t', '\n', '\r':
			i++
			continue
		}
		break
	}
	return i
}

func rtDigitsEnd(data []byte, i int) int {
	for i < len(data) && data[i] >= '0' && data[i] <= '9' {
		i++
	}
	return i
}
