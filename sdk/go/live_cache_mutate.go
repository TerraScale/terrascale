package terrascale

import "context"

type liveCacheMutator struct {
	c *LiveQueryCache
}

func (mu *liveCacheMutator) Insert(ctx context.Context, collection string, data Document, opts *LiveInsertOptions) *LiveMutation {
	var into []*LiveQuery
	if opts != nil {
		into = opts.Into
	}
	pool := mu.c.route(collection, into)
	return pool.session.insert(ctx, collection, data, opts, mu.c.hooks(pool, collection))
}

func (mu *liveCacheMutator) Update(ctx context.Context, collection, id string, patch Patch, opts *LiveUpdateOptions) *LiveMutation {
	pool := mu.c.route(collection, nil)
	return pool.session.update(ctx, collection, id, patch, opts, mu.c.hooks(pool, collection))
}

func (mu *liveCacheMutator) Upsert(ctx context.Context, collection, id string, data Document, opts *LiveUpsertOptions) *LiveMutation {
	var into []*LiveQuery
	if opts != nil {
		into = opts.Into
	}
	pool := mu.c.route(collection, into)
	return pool.session.upsert(ctx, collection, id, data, opts, mu.c.hooks(pool, collection))
}

func (mu *liveCacheMutator) Delete(ctx context.Context, collection, id string) *LiveMutation {
	pool := mu.c.route(collection, nil)
	return pool.session.remove(ctx, collection, id, mu.c.hooks(pool, collection))
}

func (c *LiveQueryCache) hooks(pool *liveCachePool, collection string) *liveHooks {
	return &liveHooks{
		onWritten: func(m *LiveMutation) {
			if m.writtenOK() {
				c.InvalidateCollection(collection)
			}
		},
		onSettled: func(*LiveMutation) {
			c.mu.Lock()
			pool.inflight = max(0, pool.inflight-1)
			closed := c.closed
			c.mu.Unlock()
			if !closed {
				c.collect(pool)
			}
		},
	}
}

func (c *LiveQueryCache) route(collection string, into []*LiveQuery) *liveCachePool {
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		opts := c.sessOpts
		session := c.db.Live(&opts)
		session.Close()
		return &liveCachePool{session: session}
	}
	pool := c.routeLocked(collection, into)
	pool.inflight++
	c.mu.Unlock()
	return pool
}

func (c *LiveQueryCache) routeLocked(collection string, into []*LiveQuery) *liveCachePool {
	for _, target := range into {
		if target == nil || target.session == nil || target.session.Closed() {
			continue
		}
		for _, p := range c.pools {
			if p.session == target.session {
				return p
			}
		}
		return &liveCachePool{session: target.session}
	}
	var best *liveCachePool
	bestCount := 0
	var counts map[*liveCachePool]int
	for _, e := range c.entries {
		if e.collection != collection || e.disposed || e.pool.session.Closed() {
			continue
		}
		if counts == nil {
			counts = make(map[*liveCachePool]int, 2)
		}
		counts[e.pool]++
		if n := counts[e.pool]; n > bestCount {
			best, bestCount = e.pool, n
		}
	}
	if best != nil {
		return best
	}
	for _, p := range c.pools {
		if !p.session.Closed() {
			return p
		}
	}
	return c.poolLocked()
}
