package terrascale

import (
	"context"
	"iter"
)

type LiveEventKind string

const (
	LiveEventSnapshot LiveEventKind = "snapshot"
	LiveEventError    LiveEventKind = "error"
)

type LiveSnapshotOf[T any] struct {
	Status    LiveStatus
	Ready     bool
	Items     []StoredDocument[T]
	Total     *int64
	At        *LiveWatermark
	Err       *SdkError
	Stale     bool
	Resyncing bool
}

type TypedLiveQuery[T any] struct {
	q *LiveQuery
}

func LiveQueryOf[T any](q *LiveQuery) *TypedLiveQuery[T] {
	if q == nil {
		return nil
	}
	return &TypedLiveQuery[T]{q: q}
}

func (q *TypedLiveQuery[T]) Live() *LiveQuery {
	if q == nil {
		return nil
	}
	return q.q
}

func (q *TypedLiveQuery[T]) Snapshot() *LiveSnapshotOf[T] {
	if q == nil || q.q == nil {
		return &LiveSnapshotOf[T]{Status: LiveStatusClosed}
	}
	snap := q.q.Get()
	items, decodeErr := decodeCachedRows[T](&q.q.decoded, snap.Items)
	outErr := snap.Err
	if outErr == nil && decodeErr != nil {
		outErr = rtSdkError(decodeErr)
	}
	ready := snap.At != nil || snap.Status == LiveStatusLive
	resyncing := snap.Status == LiveStatusReconnecting || (snap.Err != nil && snap.Err.Code == CodeDigestMismatch)
	stale := snap.At != nil && (snap.Status == LiveStatusReconnecting || snap.Status == LiveStatusError || snap.Status == LiveStatusClosed)
	return &LiveSnapshotOf[T]{
		Status:    snap.Status,
		Ready:     ready,
		Items:     items,
		Total:     snap.Total,
		At:        snap.At,
		Err:       outErr,
		Stale:     stale,
		Resyncing: resyncing,
	}
}

func (q *TypedLiveQuery[T]) Items() []StoredDocument[T] {
	return q.Snapshot().Items
}

func (q *TypedLiveQuery[T]) Changes() (<-chan struct{}, func()) {
	if q == nil || q.q == nil {
		ch := make(chan struct{})
		close(ch)
		return ch, func() {}
	}
	return q.q.Changes()
}

func (q *TypedLiveQuery[T]) Subscribe(fn func()) func() {
	if q == nil || q.q == nil {
		return func() {}
	}
	return q.q.Subscribe(fn)
}

func (q *TypedLiveQuery[T]) Close() error {
	if q != nil && q.q != nil {
		q.q.Close()
	}
	return nil
}

func (q *LiveQuery) Snapshots(ctx context.Context) iter.Seq2[*LiveSnapshot, error] {
	if ctx == nil {
		ctx = context.Background()
	}
	return func(yield func(*LiveSnapshot, error) bool) {
		if q == nil {
			return
		}
		if err := ctx.Err(); err != nil {
			yield(nil, contextError(ctx, err))
			return
		}
		ch, cancel := q.Changes()
		defer cancel()
		snap := q.Get()
		if !yield(snap, nil) || snap.Status == LiveStatusClosed || q.Closed() {
			return
		}
		for {
			select {
			case <-ctx.Done():
				yield(nil, contextError(ctx, ctx.Err()))
				return
			case _, ok := <-ch:
				snap = q.Get()
				if !yield(snap, nil) || !ok || snap.Status == LiveStatusClosed {
					return
				}
			}
		}
	}
}

func (q *TypedLiveQuery[T]) Snapshots(ctx context.Context) iter.Seq2[*LiveSnapshotOf[T], error] {
	if ctx == nil {
		ctx = context.Background()
	}
	return func(yield func(*LiveSnapshotOf[T], error) bool) {
		if q == nil || q.q == nil {
			return
		}
		if err := ctx.Err(); err != nil {
			yield(nil, contextError(ctx, err))
			return
		}
		ch, cancel := q.Changes()
		defer cancel()
		snap := q.Snapshot()
		if !yield(snap, nil) || snap.Status == LiveStatusClosed || q.q.Closed() {
			return
		}
		for {
			select {
			case <-ctx.Done():
				yield(nil, contextError(ctx, ctx.Err()))
				return
			case _, ok := <-ch:
				snap = q.Snapshot()
				if !yield(snap, nil) || !ok || snap.Status == LiveStatusClosed {
					return
				}
			}
		}
	}
}

func (c *Collection[T]) LiveTyped(ctx context.Context, query *LiveQueryOptions, opts *LiveSessionOptions) (*TypedLiveQuery[T], error) {
	handle, err := c.Live(ctx, query, opts)
	if err != nil {
		return nil, err
	}
	return LiveQueryOf[T](handle), nil
}

func (c *Collection[T]) WatchTyped(ctx context.Context, query *QueryBuilder[T], opts *LiveSessionOptions) (*TypedLiveQuery[T], error) {
	handle, err := c.LiveFromQuery(ctx, query, opts)
	if err != nil {
		return nil, err
	}
	return LiveQueryOf[T](handle), nil
}

func (c *Collection[T]) LiveDoc(ctx context.Context, id string, opts *LiveDocOptions, sessOpts *LiveSessionOptions) (*TypedLiveQuery[T], error) {
	s := c.db.Live(liveSessionContext(ctx, sessOpts))
	handle, err := s.Doc(c.name, id, opts)
	if err != nil {
		s.Close()
		return nil, err
	}
	return LiveQueryOf[T](s.Own(handle)), nil
}

func (c *Collection[T]) LiveSearch(ctx context.Context, query string, opts *LiveSearchOptions, sessOpts *LiveSessionOptions) (*TypedLiveQuery[T], error) {
	s := c.db.Live(liveSessionContext(ctx, sessOpts))
	handle, err := s.Search(c.name, query, opts)
	if err != nil {
		s.Close()
		return nil, err
	}
	return LiveQueryOf[T](s.Own(handle)), nil
}

func (c *Collection[T]) LiveAggregate(ctx context.Context, opts LiveAggregateOptions, sessOpts *LiveSessionOptions) (*LiveQuery, error) {
	s := c.db.Live(liveSessionContext(ctx, sessOpts))
	handle, err := s.Aggregate(c.name, opts)
	if err != nil {
		s.Close()
		return nil, err
	}
	return s.Own(handle), nil
}

type liveAttachProbe struct {
	db         *Database
	collection string
	ok         bool
}

type liveAttachProbeKey struct{}

func probeQueryTarget[T any](q *QueryBuilder[T]) (*Database, string, *SdkError) {
	if q == nil {
		return nil, "", liveInvalidInput("Query builder must not be nil.")
	}
	if q.watch == nil {
		return nil, "", liveInvalidInput("Query builder is not bound to a collection.")
	}
	probe := &liveAttachProbe{}
	ctx := context.WithValue(context.Background(), liveAttachProbeKey{}, probe)
	_, _ = q.watch(ctx, q, nil)
	if !probe.ok {
		return nil, "", liveInvalidInput("Query builder is not bound to a TerraScale collection.")
	}
	return probe.db, probe.collection, nil
}

func WatchOnSession[T any](s *LiveSession, q *QueryBuilder[T], opts *LiveNameOptions) (*LiveQuery, error) {
	if s == nil {
		return nil, liveInvalidInput("Live session must not be nil.")
	}
	db, collection, err := probeQueryTarget(q)
	if err != nil {
		return nil, err
	}
	if s.t != db.t || s.dbBase != db.base {
		return nil, liveInvalidInput("Query belongs to a different database than the live session.")
	}
	return s.QueryFromRequest(collection, q.ToRequest(), opts)
}

func liveQueryOptsFromRequest(req QueryRequest) *LiveQueryOptions {
	opts := &LiveQueryOptions{
		Where:   cloneFilterPtr(req.Where),
		Include: liveIncludes(req.Include),
		Select:  liveSelect(req.Select),
		Total:   req.IncludeTotal != nil && *req.IncludeTotal,
	}
	if len(req.Sort) > 0 {
		opts.Sort = normalizeSorts(req.Sort)
	}
	if req.Limit != nil {
		opts.Limit = Int(*req.Limit)
	}
	return opts
}

func (c *LiveQueryCache) errorSubscription(key, collection string, invalid *SdkError) *CachedLiveSubscription {
	store := newLiveStore(liveStoreOptions{
		Name:       key,
		Collection: collection,
		Kind:       LiveKindQuery,
	})
	store.SetStatus(LiveStatusError, invalid)
	store.Refresh()
	store.MarkClosed(invalid)
	return &CachedLiveSubscription{key: key, handle: &LiveQuery{store: store}, retain: liveNoopRetain}
}

func AcquireWatch[T any](c *LiveQueryCache, q *QueryBuilder[T], keyOverride string) *CachedLiveSubscription {
	if c == nil {
		return &CachedLiveSubscription{key: keyOverride, retain: liveNoopRetain}
	}
	db, collection, err := probeQueryTarget(q)
	if err != nil {
		return c.errorSubscription(keyOverride, "", err)
	}
	if cacheDB, ok := c.db.(*Database); ok && (cacheDB.t != db.t || cacheDB.base != db.base) {
		return c.errorSubscription(keyOverride, collection, liveInvalidInput("Query belongs to a different database than the live query cache."))
	}
	req := q.ToRequest()
	if _, invalid := liveRequestInput(collection, &req); invalid != nil {
		return c.errorSubscription(keyOverride, collection, invalid)
	}
	key := keyOverride
	if key == "" {
		key = liveCacheKey("query", collection, liveQueryOptsFromRequest(req))
	}
	return c.acquire(key, collection, func(s *LiveSession) *LiveQuery {
		h, _ := s.QueryFromRequest(collection, req, nil)
		return h
	})
}
