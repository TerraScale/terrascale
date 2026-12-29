package terrascale

import "context"

func (db *Database) Live(opts *LiveSessionOptions) *LiveSession {
	s := newLiveSession(db.t, db.path, opts)
	s.dbBase = db.base
	return s
}

func (c *Collection[T]) Live(ctx context.Context, query *LiveQueryOptions, opts *LiveSessionOptions) (*LiveQuery, error) {
	s := c.db.Live(liveSessionContext(ctx, opts))
	handle, err := s.Query(c.name, query)
	if err != nil {
		s.Close()
		return nil, err
	}
	return s.Own(handle), nil
}

func (c *Collection[T]) LiveFromQuery(ctx context.Context, query *QueryBuilder[T], opts *LiveSessionOptions) (*LiveQuery, error) {
	if ctx != nil {
		if probe, ok := ctx.Value(liveAttachProbeKey{}).(*liveAttachProbe); ok {
			probe.db = c.db
			probe.collection = c.name
			probe.ok = true
			return nil, nil
		}
	}
	var req QueryRequest
	if query != nil {
		req = query.ToRequest()
	}
	s := c.db.Live(liveSessionContext(ctx, opts))
	handle, err := s.QueryFromRequest(c.name, req, nil)
	if err != nil {
		s.Close()
		return nil, err
	}
	return s.Own(handle), nil
}

func liveSessionContext(ctx context.Context, opts *LiveSessionOptions) *LiveSessionOptions {
	if ctx == nil || ctx.Done() == nil {
		return opts
	}
	var out LiveSessionOptions
	if opts != nil {
		if opts.Context != nil {
			return opts
		}
		out = *opts
	}
	out.Context = ctx
	return &out
}

var _ LiveCacheDatabase = (*Database)(nil)
