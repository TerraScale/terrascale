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

type liveTask struct {
	sub *liveSub
	fn  func()
}

type liveDispatcher struct {
	mu      sync.Mutex
	queue   []liveTask
	spare   []liveTask
	running bool
	onPanic func(any)
}

func (d *liveDispatcher) mark(sub *liveSub) {
	d.mu.Lock()
	if !sub.queued {
		sub.queued = true
		d.queue = append(d.queue, liveTask{sub: sub})
	}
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
	return true
}

func (d *liveDispatcher) run() {
	var panics []any
	d.mu.Lock()
	for len(d.queue) > 0 {
		batch := d.queue
		d.queue = d.spare[:0]
		d.spare = nil
		for _, task := range batch {
			if task.sub != nil {
				task.sub.queued = false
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
				if v, panicked := callListener(fn); panicked {
					panics = append(panics, v)
				}
			}
			batch[i] = liveTask{}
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
