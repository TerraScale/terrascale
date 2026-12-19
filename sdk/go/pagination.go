package terrascale

import (
	"context"
	"encoding/json"
	"iter"
	"reflect"
	"strconv"
)

type Page[T any] struct {
	Items      []T
	NextCursor string
}

type PageOptions struct {
	Limit  *int
	Cursor string
}

func (o *PageOptions) apply(q *queryParams) {
	if o == nil {
		return
	}
	q.addInt("limit", o.Limit)
	q.add("cursor", o.Cursor)
}

func unwrapArrayField(raw json.RawMessage, key, article string) (json.RawMessage, map[string]json.RawMessage, error) {
	var body map[string]json.RawMessage
	if firstJSONByte(raw) == '{' && json.Unmarshal(raw, &body) == nil {
		if items, ok := body[key]; ok && firstJSONByte(items) == '[' {
			return items, body, nil
		}
	}
	e := parseError("Expected a JSON object with "+article+" \""+key+"\" array.", 0, nil)
	e.Body = append([]byte(nil), raw...)
	return nil, nil, e
}

func fetchArrayField[T any](ctx context.Context, t *transport, c *call, key, article string) ([]T, map[string]json.RawMessage, error) {
	var raw json.RawMessage
	if err := t.do(ctx, c, &raw); err != nil {
		return nil, nil, err
	}
	items, body, err := unwrapArrayField(raw, key, article)
	if err != nil {
		return nil, nil, err
	}
	var out []T
	if err := unmarshalExact(items, &out); err != nil {
		return nil, nil, NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON response: "+err.Error(), 0, err)
	}
	return out, body, nil
}

func fetchPage[T any](ctx context.Context, t *transport, c *call, key string) (*Page[T], error) {
	items, body, err := fetchArrayField[T](ctx, t, c, key, "an")
	if err != nil {
		return nil, err
	}
	page := &Page[T]{Items: items}
	if next, ok := body["nextCursor"]; ok {
		page.NextCursor = rawString(next)
	}
	return page, nil
}

type CursorPage interface {
	PageCursor() (next string, hasMore bool)
}

func (p *Page[T]) PageCursor() (string, bool) {
	return p.NextCursor, true
}

func (r *QueryResponse[T]) PageCursor() (string, bool) {
	return r.NextCursor, true
}

func StreamCursorPages[P CursorPage](ctx context.Context, initialCursor string, fetch func(ctx context.Context, cursor string) (P, error)) iter.Seq2[P, error] {
	if ctx == nil {
		ctx = context.Background()
	}
	return func(yield func(P, error) bool) {
		seen := make(map[string]struct{}, 8)
		cursor := initialCursor
		if cursor != "" {
			seen[cursor] = struct{}{}
		}
		for {
			if err := ctx.Err(); err != nil {
				var zero P
				yield(zero, contextError(ctx, err))
				return
			}
			page, err := fetch(ctx, cursor)
			if err == nil && nilPage(page) {
				err = NewSdkError(KindParse, CodeEmptyResponse, "The page fetcher returned neither a page nor an error.", 0, nil)
			}
			if !yield(page, err) || err != nil {
				return
			}
			next, hasMore := page.PageCursor()
			if !hasMore || next == "" {
				return
			}
			if _, dup := seen[next]; dup {
				var zero P
				yield(zero, NewSdkError(KindParse, CodeInvalidCursor, "The server returned cursor "+strconv.Quote(next)+" a second time; the page stream stopped instead of looping.", 0, nil))
				return
			}
			seen[next] = struct{}{}
			cursor = next
		}
	}
}

func nilPage[P CursorPage](page P) bool {
	v := reflect.ValueOf(page)
	if !v.IsValid() {
		return true
	}
	switch v.Kind() {
	case reflect.Pointer, reflect.Interface, reflect.Map, reflect.Slice, reflect.Func, reflect.Chan:
		return v.IsNil()
	}
	return false
}
