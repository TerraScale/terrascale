package terrascale

import "context"

func (db *Database) Live(opts *LiveSessionOptions) *LiveSession {
	return newLiveSession(db.t, db.path, opts)
}

func (c *Collection[T]) Live(ctx context.Context, query *LiveQueryOptions, opts *LiveSessionOptions) (*LiveQuery, error) {
	s := c.db.Live(liveSessionContext(ctx, opts))
	handle, err := s.Query(c.name, query)
	return s.Own(handle), err
}

func (c *Collection[T]) LiveFromQuery(ctx context.Context, query *QueryBuilder[T], opts *LiveSessionOptions) (*LiveQuery, error) {
	var req QueryRequest
	if query != nil {
		req = query.ToRequest()
	}
	s := c.db.Live(liveSessionContext(ctx, opts))
	handle, err := s.QueryFromRequest(c.name, req, nil)
	return s.Own(handle), err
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
