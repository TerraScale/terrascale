package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
)

type UndecodableDocument struct {
	ID        string
	CreatedAt string
	UpdatedAt string
	Raw       json.RawMessage
	Err       error
}

type LenientQueryResponse[T any] struct {
	Items       []StoredDocument[T]
	Undecodable []UndecodableDocument
	Total       *int64
	HasMore     bool
	NextCursor  string
}

type lenientSinkKey struct{}

type lenientSink[T any] struct {
	resp *LenientQueryResponse[T]
	err  error
	used bool
}

func (c *Collection[T]) runQueryOrLenient(ctx context.Context, req QueryRequest) (*QueryResponse[T], error) {
	if ctx != nil {
		if sink, ok := ctx.Value(lenientSinkKey{}).(*lenientSink[T]); ok && sink != nil {
			sink.used = true
			sink.resp, sink.err = c.RunQueryLenient(ctx, req)
			return nil, sink.err
		}
	}
	return c.RunQuery(ctx, req)
}

func decodeLenientQueryResponse[T any](raw json.RawMessage) (*LenientQueryResponse[T], error) {
	var env struct {
		Items      []json.RawMessage `json:"items"`
		Total      *int64            `json:"total"`
		HasMore    *bool             `json:"hasMore"`
		NextCursor string            `json:"nextCursor"`
	}
	if err := json.Unmarshal(raw, &env); err != nil {
		return nil, NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON response: "+err.Error(), 0, err)
	}
	out := &LenientQueryResponse[T]{
		Items:       make([]StoredDocument[T], 0, len(env.Items)),
		Undecodable: []UndecodableDocument{},
		Total:       env.Total,
		NextCursor:  env.NextCursor,
	}
	if env.HasMore != nil {
		out.HasMore = *env.HasMore
	} else {
		out.HasMore = env.NextCursor != ""
	}
	for _, rawItem := range env.Items {
		var row struct {
			ID        string          `json:"id"`
			CreatedAt string          `json:"createdAt"`
			UpdatedAt string          `json:"updatedAt"`
			Score     *float64        `json:"score"`
			Data      json.RawMessage `json:"data"`
		}
		if err := json.Unmarshal(rawItem, &row); err != nil {
			out.Undecodable = append(out.Undecodable, UndecodableDocument{
				Raw: append(json.RawMessage(nil), rawItem...),
				Err: err,
			})
			continue
		}
		if firstJSONByte(row.Data) != '{' {
			out.Undecodable = append(out.Undecodable, UndecodableDocument{
				ID:        row.ID,
				CreatedAt: row.CreatedAt,
				UpdatedAt: row.UpdatedAt,
				Raw:       append(json.RawMessage(nil), row.Data...),
				Err:       parseError("Document data must be a JSON object.", 0, nil),
			})
			continue
		}
		var data T
		if err := unmarshalExact(row.Data, &data); err != nil {
			out.Undecodable = append(out.Undecodable, UndecodableDocument{
				ID:        row.ID,
				CreatedAt: row.CreatedAt,
				UpdatedAt: row.UpdatedAt,
				Raw:       append(json.RawMessage(nil), row.Data...),
				Err:       err,
			})
			continue
		}
		out.Items = append(out.Items, StoredDocument[T]{
			ID:        row.ID,
			CreatedAt: row.CreatedAt,
			UpdatedAt: row.UpdatedAt,
			Data:      data,
			Score:     row.Score,
		})
	}
	return out, nil
}

func (c *Collection[T]) RunQueryLenient(ctx context.Context, req QueryRequest) (*LenientQueryResponse[T], error) {
	q, ok, err := buildCanonicalQueryParams(&req)
	if err != nil {
		return nil, err
	}
	var raw json.RawMessage
	if ok {
		path, err := c.ref.sub("documents")
		if err != nil {
			return nil, err
		}
		if err := c.ref.t.do(ctx, &call{method: http.MethodGet, path: path, query: q, readToken: true, readProject: c.db.projectID}, &raw); err != nil {
			return nil, err
		}
		return decodeLenientQueryResponse[T](raw)
	}
	path, err := c.ref.sub("query")
	if err != nil {
		return nil, err
	}
	body, err := req.AppendJSON(make([]byte, 0, 256))
	if err != nil {
		return nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	if err := c.ref.t.do(ctx, &call{method: http.MethodPost, path: path, json: json.RawMessage(body), idem: true}, &raw); err != nil {
		return nil, err
	}
	return decodeLenientQueryResponse[T](raw)
}

func (c *Collection[T]) ListLenient(ctx context.Context, opts *ListOptions) (*LenientQueryResponse[T], error) {
	return c.RunQueryLenient(ctx, listOptionsToQueryRequest(opts))
}

func (c *Collection[T]) SearchLenient(ctx context.Context, query string, opts *SearchOptions) (*LenientQueryResponse[T], error) {
	if err := validateSearch(query, opts); err != nil {
		return nil, err
	}
	path, err := c.ref.sub("search")
	if err != nil {
		return nil, err
	}
	q, ok, err := buildCanonicalSearchParams(query, opts, false)
	if err != nil {
		return nil, err
	}
	var raw json.RawMessage
	if ok {
		if err := c.ref.t.do(ctx, &call{method: http.MethodGet, path: path, query: q, readToken: true, readProject: c.db.projectID}, &raw); err != nil {
			return nil, err
		}
		return decodeLenientQueryResponse[T](raw)
	}
	req := buildSearchRequest(query, opts, false)
	if err := c.ref.t.do(ctx, &call{method: http.MethodPost, path: path, json: req, idem: true}, &raw); err != nil {
		return nil, err
	}
	return decodeLenientQueryResponse[T](raw)
}

func (b *QueryBuilder[T]) RunLenient(ctx context.Context) (*LenientQueryResponse[T], error) {
	if b.exec == nil {
		return nil, invalidRequestError("Query builder has no executor.", nil)
	}
	if ctx == nil {
		ctx = context.Background()
	}
	sink := &lenientSink[T]{}
	resp, err := b.exec(context.WithValue(ctx, lenientSinkKey{}, sink), b.ToRequest())
	if sink.used {
		return sink.resp, sink.err
	}
	if err != nil {
		return nil, err
	}
	if resp == nil {
		return &LenientQueryResponse[T]{Items: []StoredDocument[T]{}, Undecodable: []UndecodableDocument{}}, nil
	}
	items := resp.Items
	if items == nil {
		items = []StoredDocument[T]{}
	}
	return &LenientQueryResponse[T]{
		Items:       items,
		Undecodable: []UndecodableDocument{},
		Total:       Ptr(resp.Total),
		HasMore:     resp.NextCursor != "",
		NextCursor:  resp.NextCursor,
	}, nil
}
