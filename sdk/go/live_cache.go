package terrascale

import (
	"context"
	"sync"
	"time"
)

type LiveCacheDatabase interface {
	Live(opts *LiveSessionOptions) *LiveSession
}

type LiveCacheOptions struct {
	LiveSessionOptions
	Grace                time.Duration
	MaxQueriesPerSession int
}

type CachedLiveSubscription struct {
	key    string
	handle *LiveQuery
	retain func() func()
}

func (c *CachedLiveSubscription) Key() string        { return c.key }
func (c *CachedLiveSubscription) Handle() *LiveQuery { return c.handle }
func (c *CachedLiveSubscription) Retain() func()     { return c.retain() }

type liveCachePool struct {
	session   *LiveSession
	authEpoch uint64
	inflight  int
	reserved  int
}

type liveCacheEntry struct {
	key        string
	collection string
	handle     *LiveQuery
	pool       *liveCachePool
	sub        *CachedLiveSubscription
	refs       int
	timer      *time.Timer
	gen        uint64
	disposed   bool
}

type liveCacheFlight struct {
	done chan struct{}
}

type liveCacheListener struct {
	fn func()
}

type LiveQueryCache struct {
	db          LiveCacheDatabase
	sessOpts    LiveSessionOptions
	grace       time.Duration
	capacity    int
	mu          sync.Mutex
	entries     map[string]*liveCacheEntry
	inflightAcq map[string]*liveCacheFlight
	pools       []*liveCachePool
	watchers    map[string][]*liveCacheListener
	closed      bool
	stopCtx     func() bool
}

func liveNoopRelease() {}

func liveNoopRetain() func() { return liveNoopRelease }

func NewLiveQueryCache(db LiveCacheDatabase, opts *LiveCacheOptions) *LiveQueryCache {
	c := &LiveQueryCache{
		db:          db,
		grace:       DefaultLiveCacheGrace,
		capacity:    DefaultMaxQueriesPerSession,
		entries:     make(map[string]*liveCacheEntry),
		inflightAcq: make(map[string]*liveCacheFlight),
		watchers:    make(map[string][]*liveCacheListener),
	}
	if opts != nil {
		c.sessOpts = opts.LiveSessionOptions
		c.grace = liveDuration(opts.Grace, DefaultLiveCacheGrace)
		if opts.MaxQueriesPerSession >= 1 {
			c.capacity = opts.MaxQueriesPerSession
		}
	}
	if c.sessOpts.MaxQueries < c.capacity {
		c.sessOpts.MaxQueries = c.capacity
	}
	if ctx := c.sessOpts.Context; ctx != nil {
		if ctx.Err() != nil {
			c.closed = true
		} else {
			c.stopCtx = context.AfterFunc(ctx, c.Close)
		}
	}
	return c
}

func (c *LiveQueryCache) Mutate() LiveMutations {
	c.renew()
	return &liveCacheMutator{c: c}
}

func (c *LiveQueryCache) Closed() bool {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.closed
}

func (c *LiveQueryCache) Size() int {
	c.mu.Lock()
	defer c.mu.Unlock()
	return len(c.entries)
}

func (c *LiveQueryCache) QueryHandles(collection string) []*LiveQuery {
	c.mu.Lock()
	defer c.mu.Unlock()
	var out []*LiveQuery
	for _, e := range c.entries {
		if e.disposed || e.handle == nil || e.handle.Closed() {
			continue
		}
		if collection != "" && e.collection != collection {
			continue
		}
		out = append(out, e.handle)
	}
	return out
}

func (c *LiveQueryCache) AcquireQuery(collection string, opts *LiveQueryOptions, keyOverride string) *CachedLiveSubscription {
	var config *LiveQueryOptions
	key := keyOverride
	if opts != nil {
		copied := *opts
		copied.Name = ""
		config = &copied
	}
	if key == "" {
		if config == nil {
			key = liveCacheKey("query", collection, nil)
		} else {
			key = liveCacheKey("query", collection, config)
		}
	}
	return c.acquire(key, collection, func(s *LiveSession) *LiveQuery {
		h, _ := s.Query(collection, config)
		return h
	})
}

func (c *LiveQueryCache) AcquireDoc(collection, id string, opts *LiveDocOptions, keyOverride string) *CachedLiveSubscription {
	var config *LiveDocOptions
	if opts != nil {
		copied := *opts
		copied.Name = ""
		config = &copied
	}
	key := keyOverride
	if key == "" {
		key = liveCacheKey("doc", collection, liveDocKey{id: id, opts: config})
	}
	return c.acquire(key, collection, func(s *LiveSession) *LiveQuery {
		h, _ := s.Doc(collection, id, config)
		return h
	})
}

func (c *LiveQueryCache) AcquireAggregate(collection string, opts LiveAggregateOptions, keyOverride string) *CachedLiveSubscription {
	opts.Name = ""
	key := keyOverride
	if key == "" {
		key = liveCacheKey("aggregate", collection, &opts)
	}
	return c.acquire(key, collection, func(s *LiveSession) *LiveQuery {
		h, _ := s.Aggregate(collection, opts)
		return h
	})
}

func (c *LiveQueryCache) AcquireSearch(collection, query string, opts *LiveSearchOptions, keyOverride string) *CachedLiveSubscription {
	var config *LiveSearchOptions
	if opts != nil {
		copied := *opts
		copied.Name = ""
		config = &copied
	}
	key := keyOverride
	if key == "" {
		key = liveCacheKey("search", collection, liveSearchKey{query: query, opts: config})
	}
	return c.acquire(key, collection, func(s *LiveSession) *LiveQuery {
		h, _ := s.Search(collection, query, config)
		return h
	})
}

func (c *LiveQueryCache) InvalidateCollection(collection string) {
	reportLivePanics(c.sessOpts.OnListenerPanic, c.invalidate(collection))
}

func (c *LiveQueryCache) invalidate(collection string) []livePanic {
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		return nil
	}
	var stale []*LiveSession
	for _, e := range c.entries {
		if e.collection != collection || e.disposed {
			continue
		}
		session := e.pool.session
		if session.Closed() {
			continue
		}
		if st := session.Status(); (st == LiveStatusReconnecting || st == LiveStatusError) && !containsSession(stale, session) {
			stale = append(stale, session)
		}
	}
	listeners := append([]*liveCacheListener(nil), c.watchers[collection]...)
	c.mu.Unlock()
	for _, session := range stale {
		session.Resync()
	}
	var panics []livePanic
	for _, l := range listeners {
		if p := callListener(l.fn); p != nil {
			panics = append(panics, *p)
		}
	}
	return panics
}

func containsSession(list []*LiveSession, s *LiveSession) bool {
	for _, v := range list {
		if v == s {
			return true
		}
	}
	return false
}

func (c *LiveQueryCache) OnInvalidate(collection string, listener func()) func() {
	c.mu.Lock()
	if c.closed || listener == nil {
		c.mu.Unlock()
		return liveNoopRelease
	}
	l := &liveCacheListener{fn: listener}
	c.watchers[collection] = append(c.watchers[collection], l)
	c.mu.Unlock()
	var once sync.Once
	return func() {
		once.Do(func() {
			c.mu.Lock()
			defer c.mu.Unlock()
			list := c.watchers[collection]
			for i, v := range list {
				if v == l {
					next := make([]*liveCacheListener, 0, len(list)-1)
					next = append(next, list[:i]...)
					next = append(next, list[i+1:]...)
					if len(next) == 0 {
						delete(c.watchers, collection)
					} else {
						c.watchers[collection] = next
					}
					return
				}
			}
		})
	}
}

func (c *LiveQueryCache) ResyncAll() {
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		return
	}
	pools := append([]*liveCachePool(nil), c.pools...)
	c.mu.Unlock()
	for _, p := range pools {
		p.session.Resync()
	}
}

func (c *LiveQueryCache) Close() {
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		return
	}
	c.closed = true
	if c.stopCtx != nil {
		c.stopCtx()
		c.stopCtx = nil
	}
	for _, e := range c.entries {
		e.disposed = true
		e.refs = 0
		c.stopTimerLocked(e)
	}
	clear(c.entries)
	pools := c.pools
	c.pools = nil
	clear(c.watchers)
	c.mu.Unlock()
	for _, p := range pools {
		p.session.Close()
	}
}

func runDeferred(fns []func()) {
	for _, fn := range fns {
		fn()
	}
}

func (c *LiveQueryCache) closedSubscription(key string, open func(*LiveSession) *LiveQuery) *CachedLiveSubscription {
	opts := c.sessOpts
	session := c.db.Live(&opts)
	session.Close()
	return &CachedLiveSubscription{key: key, handle: open(session), retain: liveNoopRetain}
}

func (c *LiveQueryCache) alive(e *liveCacheEntry) bool {
	return e != nil && !e.disposed && !e.handle.Closed() && !e.pool.session.Closed()
}

func (c *LiveQueryCache) acquire(key, collection string, open func(*LiveSession) *LiveQuery) *CachedLiveSubscription {
	for {
		c.mu.Lock()
		deferred := c.renewLocked(nil)
		if e := c.entries[key]; e != nil {
			if c.alive(e) {
				if e.refs == 0 && c.grace > 0 {
					c.armLocked(e)
				}
				c.mu.Unlock()
				runDeferred(deferred)
				return e.sub
			}
			deferred = c.disposeLocked(e, deferred)
		}
		if c.closed {
			c.mu.Unlock()
			runDeferred(deferred)
			return c.closedSubscription(key, open)
		}
		if flight := c.inflightAcq[key]; flight != nil {
			c.mu.Unlock()
			runDeferred(deferred)
			<-flight.done
			continue
		}
		flight := &liveCacheFlight{done: make(chan struct{})}
		c.inflightAcq[key] = flight
		pool := c.poolLocked()
		pool.reserved++
		c.mu.Unlock()
		runDeferred(deferred)
		handle, panicked := openLiveHandleSafe(pool.session, open)
		c.mu.Lock()
		pool.reserved--
		delete(c.inflightAcq, key)
		close(flight.done)
		if panicked {
			c.mu.Unlock()
			c.collect(pool)
			return c.closedSubscription(key, open)
		}
		if c.closed {
			c.mu.Unlock()
			handle.Close()
			return &CachedLiveSubscription{key: key, handle: handle, retain: liveNoopRetain}
		}
		if poolStale(pool) {
			deferred = c.renewLocked(nil)
			c.mu.Unlock()
			handle.Close()
			runDeferred(deferred)
			continue
		}
		deferred = nil
		if e := c.entries[key]; e != nil {
			if c.alive(e) {
				if e.refs == 0 && c.grace > 0 {
					c.armLocked(e)
				}
				c.mu.Unlock()
				handle.Close()
				c.collect(pool)
				return e.sub
			}
			deferred = c.disposeLocked(e, deferred)
		}
		entry := &liveCacheEntry{key: key, collection: collection, handle: handle, pool: pool}
		entry.sub = &CachedLiveSubscription{key: key, handle: handle, retain: func() func() { return c.retainEntry(entry) }}
		c.entries[key] = entry
		if c.grace > 0 {
			c.armLocked(entry)
		}
		c.mu.Unlock()
		runDeferred(deferred)
		return entry.sub
	}
}

func openLiveHandleSafe(session *LiveSession, open func(*LiveSession) *LiveQuery) (handle *LiveQuery, panicked bool) {
	defer func() {
		if recover() != nil {
			panicked = true
		}
	}()
	return open(session), false
}

func (c *LiveQueryCache) retainEntry(entry *liveCacheEntry) func() {
	c.mu.Lock()
	if entry.disposed || c.closed {
		c.mu.Unlock()
		return liveNoopRelease
	}
	entry.refs++
	c.stopTimerLocked(entry)
	c.mu.Unlock()
	var once sync.Once
	return func() {
		once.Do(func() { c.releaseEntry(entry) })
	}
}

func (c *LiveQueryCache) releaseEntry(entry *liveCacheEntry) {
	c.mu.Lock()
	if entry.disposed {
		c.mu.Unlock()
		return
	}
	entry.refs = max(0, entry.refs-1)
	var deferred []func()
	if entry.refs == 0 {
		if c.grace == 0 {
			deferred = c.disposeLocked(entry, nil)
		} else {
			c.armLocked(entry)
		}
	}
	c.mu.Unlock()
	runDeferred(deferred)
}

func (c *LiveQueryCache) stopTimerLocked(entry *liveCacheEntry) {
	entry.gen++
	if entry.timer != nil {
		entry.timer.Stop()
		entry.timer = nil
	}
}

func (c *LiveQueryCache) armLocked(entry *liveCacheEntry) {
	c.stopTimerLocked(entry)
	gen := entry.gen
	entry.timer = time.AfterFunc(c.grace, func() {
		c.mu.Lock()
		if entry.gen != gen || entry.disposed {
			c.mu.Unlock()
			return
		}
		entry.timer = nil
		var deferred []func()
		if entry.refs == 0 {
			deferred = c.disposeLocked(entry, nil)
		}
		c.mu.Unlock()
		runDeferred(deferred)
	})
}

func (c *LiveQueryCache) disposeLocked(entry *liveCacheEntry, deferred []func()) []func() {
	if entry.disposed {
		return deferred
	}
	entry.disposed = true
	entry.refs = 0
	c.stopTimerLocked(entry)
	if c.entries[entry.key] == entry {
		delete(c.entries, entry.key)
	}
	handle, pool := entry.handle, entry.pool
	return append(deferred, func() {
		handle.Close()
		c.collect(pool)
	})
}

func poolStale(p *liveCachePool) bool {
	return p != nil && p.session != nil && p.session.t != nil && p.session.t.authEpoch.Load() != p.authEpoch
}

func (c *LiveQueryCache) renew() {
	c.mu.Lock()
	deferred := c.renewLocked(nil)
	c.mu.Unlock()
	runDeferred(deferred)
}

func (c *LiveQueryCache) renewLocked(deferred []func()) []func() {
	var stale map[*liveCachePool]struct{}
	for i := len(c.pools) - 1; i >= 0; i-- {
		p := c.pools[i]
		if poolStale(p) {
			if stale == nil {
				stale = make(map[*liveCachePool]struct{})
			}
			stale[p] = struct{}{}
			c.pools = append(c.pools[:i], c.pools[i+1:]...)
		}
	}
	if len(stale) == 0 {
		return deferred
	}
	for _, e := range c.entries {
		if _, ok := stale[e.pool]; ok {
			deferred = c.disposeLocked(e, deferred)
		}
	}
	for p := range stale {
		session := p.session
		deferred = append(deferred, session.Close)
	}
	return deferred
}

func (c *LiveQueryCache) poolLocked() *liveCachePool {
	var best *liveCachePool
	bestSize := -1
	for i := len(c.pools) - 1; i >= 0; i-- {
		p := c.pools[i]
		if p.session.Closed() {
			c.pools = append(c.pools[:i], c.pools[i+1:]...)
			continue
		}
		if poolStale(p) {
			continue
		}
		size := p.session.Size() + p.reserved
		if size < c.capacity && size > bestSize {
			best, bestSize = p, size
		}
	}
	if best != nil {
		return best
	}
	opts := c.sessOpts
	session := c.db.Live(&opts)
	var epoch uint64
	if session.t != nil {
		epoch = session.t.authEpoch.Load()
	}
	created := &liveCachePool{session: session, authEpoch: epoch}
	c.pools = append(c.pools, created)
	return created
}

func (c *LiveQueryCache) collect(pool *liveCachePool) {
	c.mu.Lock()
	index := -1
	for i, p := range c.pools {
		if p == pool {
			index = i
			break
		}
	}
	if index < 0 {
		c.mu.Unlock()
		return
	}
	closeIt := false
	if pool.session.Closed() {
		c.pools = append(c.pools[:index], c.pools[index+1:]...)
	} else if pool.session.Size() == 0 && pool.inflight == 0 && pool.reserved == 0 {
		c.pools = append(c.pools[:index], c.pools[index+1:]...)
		closeIt = true
	}
	c.mu.Unlock()
	if closeIt {
		pool.session.Close()
	}
}
