package terrascale

import (
	"context"
	"encoding/json"
	"strconv"
	"sync"
	"time"
)

const liveReleaseGrace = 30 * time.Second

type liveEntry struct {
	store    *liveStore
	handle   *LiveQuery
	query    json.RawMessage
	invalid  *SdkError
	failed   *SdkError
	excluded bool
	pos      *LiveWatermark
	resume   bool
	live     bool
	touched  bool
	diverged bool
}

type LiveSession struct {
	t              *transport
	path           func(rest ...string) (string, error)
	dbBase         string
	cfg            liveConfig
	disp           *liveDispatcher
	layer          *liveLayer
	mu             sync.Mutex
	entries        map[string]*liveEntry
	counter        int
	closed         bool
	connectedOnce  bool
	scheduled      bool
	schedIsRelease bool
	schedTimer     *time.Timer
	schedGen       uint64
	connCancel     context.CancelFunc
	status         LiveStatus
	err            *SdkError
	watermark      *LiveWatermark
	sid            string
	owner          *liveStore
	stopCtx        func() bool
	active         int
	done           chan struct{}
	doneClosed     bool
	fired          []func()
}

func newLiveSession(t *transport, dbPath func(rest ...string) (string, error), opts *LiveSessionOptions) *LiveSession {
	cfg := resolveLiveConfig(opts)
	s := &LiveSession{
		t:       t,
		path:    dbPath,
		cfg:     cfg,
		disp:    &liveDispatcher{onPanic: cfg.onPanic},
		entries: make(map[string]*liveEntry),
		status:  LiveStatusConnecting,
		done:    make(chan struct{}),
	}
	s.layer = &liveLayer{s: s}
	if ctx := cfg.ctx; ctx != nil {
		if ctx.Err() != nil {
			s.closed = true
			s.status = LiveStatusClosed
			s.maybeDoneLocked()
		} else {
			s.stopCtx = context.AfterFunc(ctx, s.Close)
		}
	}
	return s
}

func (s *LiveSession) Mutate() LiveMutations {
	return &LiveMutator{s: s}
}

func (s *LiveSession) Status() LiveStatus {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.status
}

func (s *LiveSession) Err() *SdkError {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.err
}

func (s *LiveSession) Watermark() *LiveWatermark {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.watermark
}

func (s *LiveSession) Closed() bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.closed
}

func (s *LiveSession) Size() int {
	s.mu.Lock()
	defer s.mu.Unlock()
	return len(s.entries)
}

func (s *LiveSession) Done() <-chan struct{} {
	return s.done
}

func (s *LiveSession) Query(collection string, opts *LiveQueryOptions) (*LiveQuery, error) {
	name := ""
	if opts != nil {
		name = opts.Name
	}
	return s.add(name, LiveKindQuery, collection, liveQueryInput(collection, opts), nil)
}

func (s *LiveSession) QueryFromRequest(collection string, req QueryRequest, opts *LiveNameOptions) (*LiveQuery, error) {
	name := ""
	if opts != nil {
		name = opts.Name
	}
	input, invalid := liveRequestInput(collection, &req)
	return s.add(name, LiveKindQuery, collection, input, invalid)
}

func (s *LiveSession) Doc(collection, id string, opts *LiveDocOptions) (*LiveQuery, error) {
	name := ""
	if opts != nil {
		name = opts.Name
	}
	var invalid *SdkError
	if id == "" {
		invalid = liveInvalidInput("A live document id must not be empty.")
	}
	return s.add(name, LiveKindDoc, collection, liveDocInput(collection, id, opts), invalid)
}

func (s *LiveSession) Search(collection, query string, opts *LiveSearchOptions) (*LiveQuery, error) {
	name := ""
	if opts != nil {
		name = opts.Name
	}
	return s.add(name, LiveKindSearch, collection, liveSearchInput(collection, query, opts), nil)
}

func (s *LiveSession) Aggregate(collection string, opts LiveAggregateOptions) (*LiveQuery, error) {
	agg, invalid := liveAggregateRequest(&opts)
	input := LiveQueryInput{Collection: collection, Aggregate: agg}
	return s.add(opts.Name, LiveKindAggregate, collection, input, invalid)
}

func (s *LiveSession) Own(handle *LiveQuery) *LiveQuery {
	if handle == nil {
		return nil
	}
	s.mu.Lock()
	if e := s.entries[handle.store.Name()]; e != nil && e.store == handle.store {
		s.owner = handle.store
	}
	s.mu.Unlock()
	return handle
}

func (s *LiveSession) Reconnect() {
	s.mu.Lock()
	if !s.closed {
		s.connectLocked()
	}
	s.unlockAndDispatch()
}

func (s *LiveSession) Resync() {
	s.mu.Lock()
	if !s.closed && len(s.entries) > 0 {
		s.connectLocked()
	}
	s.unlockAndDispatch()
}

func (s *LiveSession) Close() {
	s.mu.Lock()
	s.closeLocked()
	s.unlockAndDispatch()
}

func (s *LiveSession) CloseAndWait(ctx context.Context) error {
	if ctx == nil {
		ctx = context.Background()
	}
	s.Close()
	select {
	case <-s.done:
	case <-ctx.Done():
		return contextError(ctx, ctx.Err())
	}
	return s.disp.wait(ctx)
}

func (s *LiveSession) closeLocked() {
	if s.closed {
		return
	}
	s.closed = true
	s.status = LiveStatusClosed
	s.cancelScheduleLocked()
	if s.connCancel != nil {
		s.connCancel()
		s.connCancel = nil
	}
	entries := s.entries
	s.entries = make(map[string]*liveEntry)
	for _, e := range entries {
		e.store.MarkClosed(nil)
	}
	s.layer.closeLocked(NewSdkError(KindAborted, CodeAborted, "The live session was closed before the write was confirmed.", 0, nil))
	if s.stopCtx != nil {
		s.stopCtx()
		s.stopCtx = nil
	}
	s.maybeDoneLocked()
}

func (s *LiveSession) maybeDoneLocked() {
	if s.closed && s.active == 0 && !s.doneClosed {
		s.doneClosed = true
		close(s.done)
	}
}

func (s *LiveSession) unlockAndDispatch() {
	fired := s.fired
	s.fired = nil
	s.mu.Unlock()
	s.disp.post(fired)
}

func (s *LiveSession) exit() {
	s.mu.Lock()
	s.active--
	s.maybeDoneLocked()
	s.unlockAndDispatch()
}

func (s *LiveSession) add(requested string, kind LiveQueryKind, collection string, input LiveQueryInput, invalid *SdkError) (*LiveQuery, error) {
	var query json.RawMessage
	if invalid == nil {
		encoded, err := marshalJSON(input)
		if err != nil {
			invalid = invalidRequestError("Failed to encode live query: "+err.Error(), err)
		}
		query = encoded
	}
	s.mu.Lock()
	name := requested
	if name == "" {
		s.counter++
		name = "q" + strconv.Itoa(s.counter)
	}
	if prev := s.entries[name]; prev != nil {
		s.releaseLocked(prev.store)
	}
	store := newLiveStore(liveStoreOptions{
		Name:       name,
		Collection: collection,
		Kind:       kind,
		OnClose:    s.release,
		Owner:      s,
	})
	handle := &LiveQuery{store: store, session: s}
	if s.closed {
		store.MarkClosed(nil)
		s.unlockAndDispatch()
		return handle, nil
	}
	if invalid == nil {
		invalid = s.cfg.invalid
	}
	if invalid == nil && s.validEntriesLocked() >= s.cfg.maxQueries {
		capErr := liveCapacityError(s.cfg.maxQueries)
		store.SetStatus(LiveStatusError, capErr)
		store.Refresh()
		s.unlockAndDispatch()
		return handle, capErr
	}
	entry := &liveEntry{store: store, handle: handle, query: query, invalid: invalid}
	s.entries[name] = entry
	if invalid != nil {
		store.SetStatus(LiveStatusError, invalid)
		store.Refresh()
		s.unlockAndDispatch()
		return handle, invalid
	}
	s.scheduleLocked()
	s.unlockAndDispatch()
	return handle, nil
}

func (s *LiveSession) validEntriesLocked() int {
	n := 0
	for _, e := range s.entries {
		if e.invalid == nil {
			n++
		}
	}
	return n
}

func (s *LiveSession) release(store *liveStore) {
	s.mu.Lock()
	s.releaseLocked(store)
	s.unlockAndDispatch()
}

func (s *LiveSession) releaseLocked(store *liveStore) {
	if s.owner == store {
		s.closeLocked()
		return
	}
	if e := s.entries[store.Name()]; e != nil && e.store == store {
		delete(s.entries, store.Name())
		if s.hasRequestLocked() {
			s.scheduleDelayLocked(liveReleaseGrace, true)
		} else {
			s.cancelScheduleLocked()
			if s.connCancel != nil {
				s.connCancel()
				s.connCancel = nil
			}
		}
		s.layer.releaseLocked(store.Collection())
	}
	store.MarkClosed(nil)
}

func (s *LiveSession) scheduleLocked() {
	if s.closed {
		return
	}
	if !s.connectedOnce && s.hasRequestLocked() {
		s.connectLocked()
		return
	}
	if s.scheduled && !s.schedIsRelease {
		return
	}
	s.cancelScheduleLocked()
	s.scheduleDelayLocked(s.cfg.debounce, false)
}

func (s *LiveSession) scheduleDelayLocked(delay time.Duration, isRelease bool) {
	if s.closed || s.scheduled {
		return
	}
	s.scheduled = true
	s.schedIsRelease = isRelease
	s.schedGen++
	gen := s.schedGen
	s.schedTimer = time.AfterFunc(delay, func() {
		s.mu.Lock()
		if s.closed || !s.scheduled || s.schedGen != gen {
			s.mu.Unlock()
			return
		}
		s.scheduled = false
		s.schedIsRelease = false
		s.schedTimer = nil
		s.connectLocked()
		s.unlockAndDispatch()
	})
}

func (s *LiveSession) cancelScheduleLocked() {
	s.scheduled = false
	s.schedIsRelease = false
	s.schedGen++
	if s.schedTimer != nil {
		s.schedTimer.Stop()
		s.schedTimer = nil
	}
}

func (s *LiveSession) hasRequestLocked() bool {
	for _, e := range s.entries {
		if e.invalid == nil && !e.excluded {
			return true
		}
	}
	return false
}

func (s *LiveSession) connectLocked() {
	s.cancelScheduleLocked()
	if s.connCancel != nil {
		s.connCancel()
		s.connCancel = nil
	}
	if s.closed || !s.hasRequestLocked() {
		return
	}
	s.connectedOnce = true
	ctx, cancel := context.WithCancel(context.Background())
	s.connCancel = cancel
	s.active++
	go s.loop(ctx, cancel)
}

func (s *LiveSession) watchesLocked(collection string) bool {
	for _, e := range s.entries {
		if e.store.Collection() == collection {
			return true
		}
	}
	return false
}

func (s *LiveSession) broadcast(ctx context.Context, status LiveStatus, err *SdkError) {
	s.mu.Lock()
	if !s.closed && ctx.Err() == nil {
		s.status = status
		s.err = err
		for _, e := range s.entries {
			if e.invalid == nil && !e.excluded {
				e.store.SetStatus(status, err)
				e.store.Refresh()
			}
		}
	}
	s.unlockAndDispatch()
}

func (s *LiveSession) openedLocked(resumed map[string]struct{}, failing *SdkError) {
	s.err = failing
	s.sid = ""
	for name, e := range s.entries {
		if e.invalid != nil || e.excluded {
			continue
		}
		_, ok := resumed[name]
		e.live = ok
		switch {
		case e.failed != nil:
			e.store.SetStatus(LiveStatusError, e.failed)
		case ok:
			e.store.SetStatus(LiveStatusLive, nil)
		case !e.store.HasSnapshot():
			status := LiveStatusReconnecting
			if e.store.Status() == LiveStatusConnecting {
				status = LiveStatusConnecting
			}
			e.store.SetStatus(status, failing)
		}
		e.store.Refresh()
	}
	if len(resumed) > 0 && failing == nil {
		s.status = LiveStatusLive
	}
}
