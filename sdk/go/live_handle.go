package terrascale

import (
	"context"
	"sync"
	"sync/atomic"
)

type LiveQuery struct {
	store   *liveStore
	session *LiveSession
	decoded liveDecodeCache
}

func (q *LiveQuery) Name() string                   { return q.store.Name() }
func (q *LiveQuery) Collection() string             { return q.store.Collection() }
func (q *LiveQuery) Kind() LiveQueryKind            { return q.store.Kind() }
func (q *LiveQuery) Get() *LiveSnapshot             { return q.store.Get() }
func (q *LiveQuery) Closed() bool                   { return q.store.Closed() }
func (q *LiveQuery) Session() *LiveSession          { return q.session }
func (q *LiveQuery) Items() []*LiveRow              { return q.store.Get().Items }
func (q *LiveQuery) Status() LiveStatus             { return q.store.Get().Status }
func (q *LiveQuery) Row(id string) (*LiveRow, bool) { return q.store.Get().Row(id) }

func (q *LiveQuery) Err() *SdkError {
	return q.store.Get().Err
}

func (q *LiveQuery) Close() {
	q.store.Close()
}

func (q *LiveQuery) Changes() (<-chan struct{}, func()) {
	return q.store.Changes()
}

func (q *LiveQuery) Subscribe(listener func()) func() {
	if listener == nil {
		return func() {}
	}
	sub := &liveSub{fn: listener}
	sub.active.Store(true)
	disp := q.session.disp
	unsubscribe := q.store.Subscribe(func() { disp.mark(sub) })
	var once sync.Once
	return func() {
		once.Do(func() {
			sub.active.Store(false)
			unsubscribe()
		})
	}
}

func LiveItems[T any](q *LiveQuery) ([]StoredDocument[T], error) {
	return decodeCachedRows[T](&q.decoded, q.store.Get().Items)
}

type liveSub struct {
	fn     func()
	active atomic.Bool
	queued atomic.Bool
}

type liveTask struct {
	sub *liveSub
	fn  func()
}

type liveDispatcher struct {
	mu      sync.Mutex
	queue   []liveTask
	spare   []liveTask
	running bool
	idle    chan struct{}
	onPanic func(any)
}

func (d *liveDispatcher) mark(sub *liveSub) {
	if sub.queued.Swap(true) {
		return
	}
	d.mu.Lock()
	d.queue = append(d.queue, liveTask{sub: sub})
	start := d.startLocked()
	d.mu.Unlock()
	if start {
		go d.run()
	}
}

func (d *liveDispatcher) post(fns []func()) {
	if len(fns) == 0 {
		return
	}
	d.mu.Lock()
	for _, fn := range fns {
		d.queue = append(d.queue, liveTask{fn: fn})
	}
	start := d.startLocked()
	d.mu.Unlock()
	if start {
		go d.run()
	}
}

func (d *liveDispatcher) startLocked() bool {
	if d.running || len(d.queue) == 0 {
		return false
	}
	d.running = true
	d.idle = make(chan struct{})
	return true
}

func (d *liveDispatcher) wait(ctx context.Context) error {
	for {
		d.mu.Lock()
		idle := d.idle
		running := d.running
		d.mu.Unlock()
		if !running || idle == nil {
			return nil
		}
		select {
		case <-idle:
		case <-ctx.Done():
			return contextError(ctx, ctx.Err())
		}
	}
}

func (d *liveDispatcher) run() {
	var panics []livePanic
	d.mu.Lock()
	for len(d.queue) > 0 {
		batch := d.queue
		d.queue = d.spare[:0]
		d.spare = nil
		for _, task := range batch {
			if task.sub != nil {
				task.sub.queued.Store(false)
			}
		}
		d.mu.Unlock()
		for i, task := range batch {
			fn := task.fn
			if task.sub != nil {
				fn = nil
				if task.sub.active.Load() {
					fn = task.sub.fn
				}
			}
			if fn != nil {
				if p := callListener(fn); p != nil {
					panics = append(panics, *p)
				}
			}
			batch[i] = liveTask{}
		}
		containLivePanics(d.onPanic, panics)
		clear(panics)
		panics = panics[:0]
		d.mu.Lock()
		if d.spare == nil && cap(batch) <= 1024 {
			d.spare = batch[:0]
		}
	}
	idle := d.idle
	d.idle = nil
	d.running = false
	d.mu.Unlock()
	if idle != nil {
		close(idle)
	}
}

func (s *liveStore) materializeSnapshot() *LiveSnapshot {
	s.mu.Lock()
	if snap := s.snapshot.Load(); snap != nil {
		s.mu.Unlock()
		return snap
	}
	gen := s.snapGen
	items := s.server
	if items == nil {
		items = emptyLiveItems
	}
	if s.itemsDirty {
		if sameLiveItems(items, s.pubItems) {
			items = s.pubItems
			if !s.rebase {
				s.touched = s.touched[:0]
			}
		} else {
			s.cell = s.nextCellLocked(items, true)
			s.pubItems = items
		}
		s.itemsDirty = false
	}
	if sameSlice(items, s.server) {
		s.shared = true
	}
	if (s.lastTotal == nil && s.hasTotal) || (s.lastTotal != nil && (!s.hasTotal || *s.lastTotal != s.total)) {
		s.lastTotal = s.totalPtrLocked()
	}
	total, cell, status, err, at := s.lastTotal, s.cell, s.status, s.err, s.at
	if !s.aggPending {
		snap := &LiveSnapshot{
			Items: items[:len(items):len(items)], Total: total, AggregateRows: s.aggregates,
			Status: status, Err: err, At: at, index: cell,
		}
		s.snapshot.Store(snap)
		s.mu.Unlock()
		return snap
	}
	var stack [4096]byte
	var raw []byte
	if len(s.aggRawBuf) <= len(stack) {
		raw = stack[:len(s.aggRawBuf)]
	} else {
		raw = make([]byte, len(s.aggRawBuf))
	}
	copy(raw, s.aggRawBuf)
	prevAgg := s.aggregates
	s.mu.Unlock()
	rows := fastParseAggRows(raw, prevAgg)
	s.mu.Lock()
	snap := &LiveSnapshot{
		Items: items[:len(items):len(items)], Total: total, AggregateRows: rows,
		Status: status, Err: err, At: at, index: cell,
	}
	if s.snapGen == gen {
		s.aggregates = rows
		s.aggPending = false
		s.snapshot.Store(snap)
	}
	s.mu.Unlock()
	return snap
}
