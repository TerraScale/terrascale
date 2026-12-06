package terrascale

import (
	"sync"
	"sync/atomic"
)

type LiveQuery struct {
	store   *LiveStore
	session *LiveSession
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
	return DecodeLiveRows[T](q.store.Get().Items)
}

type liveSub struct {
	fn     func()
	active atomic.Bool
	queued bool
}

type liveDispatcher struct {
	mu      sync.Mutex
	queue   []*liveSub
	spare   []*liveSub
	running bool
	onPanic func(any)
}

func (d *liveDispatcher) mark(sub *liveSub) {
	d.mu.Lock()
	if !sub.queued {
		sub.queued = true
		d.queue = append(d.queue, sub)
	}
	d.mu.Unlock()
}

func (d *liveDispatcher) flush() {
	d.mu.Lock()
	if d.running || len(d.queue) == 0 {
		d.mu.Unlock()
		return
	}
	d.running = true
	var panics []any
	for len(d.queue) > 0 {
		batch := d.queue
		d.queue = d.spare[:0]
		d.spare = nil
		for _, sub := range batch {
			sub.queued = false
		}
		d.mu.Unlock()
		for i, sub := range batch {
			if sub.active.Load() {
				if v, panicked := callListener(sub.fn); panicked {
					panics = append(panics, v)
				}
			}
			batch[i] = nil
		}
		d.mu.Lock()
		if d.spare == nil && cap(batch) <= 1024 {
			d.spare = batch[:0]
		}
	}
	d.running = false
	d.mu.Unlock()
	reportLivePanics(d.onPanic, panics)
}

func reportLivePanics(handler func(any), panics []any) {
	if len(panics) == 0 {
		return
	}
	if handler == nil {
		panic(panics[0])
	}
	for _, v := range panics {
		handler(v)
	}
}
