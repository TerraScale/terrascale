package terrascale

import (
	"context"
	"net/http"
)

type SearchOptions struct {
	Limit        *int
	Offset       *int
	Where        *FilterNode
	Include      []IncludeSpec
	Select       []string
	IncludeTotal *bool
	Match        SearchMatch
	Languages    []SearchLanguage
	Scores       bool
	Vector       *SearchVector
}

func validateSearch(query string, opts *SearchOptions) error {
	if trimJSSpace(query) == "" {
		return validationError("query must not be blank.")
	}
	if opts != nil {
		if opts.Limit != nil && *opts.Limit < 1 {
			return validationError("limit must be at least 1.")
		}
		if opts.Offset != nil && *opts.Offset < 0 {
			return validationError("offset must be at least 0.")
		}
	}
	return nil
}

func buildSearchRequest(query string, opts *SearchOptions, idsOnly bool) *SearchRequest {
	req := &SearchRequest{Query: query, IDsOnly: idsOnly}
	if opts != nil {
		req.Limit = opts.Limit
		req.Offset = opts.Offset
		req.Where = opts.Where
		req.IncludeTotal = opts.IncludeTotal
		req.Match = opts.Match
		req.Languages = opts.Languages
		req.Scores = opts.Scores
		req.Vector = opts.Vector
		if len(opts.Include) > 0 {
			req.Include = make([]IncludeSpec, len(opts.Include))
			for i := range opts.Include {
				req.Include[i] = cloneInclude(&opts.Include[i], true)
			}
		}
		if len(opts.Select) > 0 {
			req.Select = opts.Select
		}
	}
	return req
}

func (c *Collection[T]) Search(ctx context.Context, query string, opts *SearchOptions) (*QueryResponse[T], error) {
	resp, err := runSearch[QueryResponse[T]](ctx, c, query, opts, false)
	return normalizeQueryResponse(resp), err
}

func (c *Collection[T]) SearchIDs(ctx context.Context, query string, opts *SearchOptions) (*SearchHits, error) {
	if opts != nil && (len(opts.Select) > 0 || len(opts.Include) > 0) {
		return nil, validationError("SearchIDs returns ids and scores only, so Select and Include cannot be set.")
	}
	return runSearch[SearchHits](ctx, c, query, opts, true)
}

func runSearch[R, T any](ctx context.Context, c *Collection[T], query string, opts *SearchOptions, idsOnly bool) (*R, error) {
	if err := validateSearch(query, opts); err != nil {
		return nil, err
	}
	if c.ref.err != nil {
		return nil, c.ref.err
	}
	q, ok, err := buildCanonicalSearchParams(query, opts, idsOnly)
	if err != nil {
		return nil, err
	}
	if ok {
		cl := c.newCall(http.MethodGet, c.paths.search)
		cl.query, cl.readToken, cl.readProject = q, true, c.db.projectID
		return fetchJSON[R](ctx, c.ref.t, cl)
	}
	cl := c.newCall(http.MethodPost, c.paths.search)
	cl.json, cl.idem = buildSearchRequest(query, opts, idsOnly), true
	return fetchJSON[R](ctx, c.ref.t, cl)
}
