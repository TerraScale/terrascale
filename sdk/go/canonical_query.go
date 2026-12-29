package terrascale

import (
	"bytes"
	"encoding/json"
	"errors"
	"slices"
	"strconv"
	"strings"
	"time"
)

const (
	maxGetQueryBytes   = 4095
	defaultQueryLimit  = 50
	defaultSearchLimit = 20
)

func canonicalFilterParam(where *FilterNode) (string, error) {
	data, err := appendCanonicalFilter(make([]byte, 0, 96), where)
	if err != nil {
		return "", invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	return string(data), nil
}

func appendCanonicalFilter(b []byte, n *FilterNode) ([]byte, error) {
	if n.invalidErr != nil {
		return nil, n.invalidErr
	}
	b = append(b, '{')
	first := true
	sep := func(key string) {
		if !first {
			b = append(b, ',')
		}
		first = false
		b = append(b, key...)
	}
	var err error
	if n.Args != nil {
		sep(`"args":[`)
		for i := range n.Args {
			if i > 0 {
				b = append(b, ',')
			}
			if b, err = appendCanonicalExpr(b, &n.Args[i]); err != nil {
				return nil, err
			}
		}
		b = append(b, ']')
	}
	if n.Children != nil {
		sep(`"children":[`)
		for i := range n.Children {
			if i > 0 {
				b = append(b, ',')
			}
			if b, err = appendCanonicalFilter(b, &n.Children[i]); err != nil {
				return nil, err
			}
		}
		b = append(b, ']')
	}
	if n.Field != "" {
		sep(`"field":`)
		b = appendJSONString(b, n.Field)
	}
	if n.Fields != nil {
		sep(`"fields":`)
		b = appendStrings(b, n.Fields)
	}
	sep(`"op":`)
	b = appendJSONString(b, string(n.Op))
	if n.RelationFilter != nil {
		sep(`"relationFilter":`)
		if b, err = appendCanonicalFilter(b, n.RelationFilter); err != nil {
			return nil, err
		}
	}
	if n.RelationName != "" {
		sep(`"relationName":`)
		b = appendJSONString(b, n.RelationName)
	}
	if n.HasValue || n.Value != nil {
		sep(`"value":`)
		if b, err = appendCanonicalJSONValue(b, n.Value); err != nil {
			return nil, err
		}
	}
	return append(b, '}'), nil
}

func appendCanonicalExpr(b []byte, e *Expr) ([]byte, error) {
	if err := e.Validate(); err != nil {
		return nil, err
	}
	var err error
	switch {
	case e.Cond != nil:
		return appendCanonicalFilter(b, e.Cond)
	case e.Op != "":
		b = append(b, `{"args":[`...)
		for i := range e.Args {
			if i > 0 {
				b = append(b, ',')
			}
			if b, err = appendCanonicalExpr(b, &e.Args[i]); err != nil {
				return nil, err
			}
		}
		b = append(b, `],"op":`...)
		b = appendJSONString(b, string(e.Op))
		return append(b, '}'), nil
	case e.HasValue || e.Value != nil:
		b = append(b, '{')
		if e.Type != "" {
			b = append(b, `"type":`...)
			b = appendJSONString(b, string(e.Type))
			b = append(b, ',')
		}
		b = append(b, `"value":`...)
		if b, err = appendCanonicalJSONValue(b, e.Value); err != nil {
			return nil, err
		}
		return append(b, '}'), nil
	case e.Field != "":
		b = append(b, `{"field":`...)
		b = appendJSONString(b, e.Field)
		return append(b, '}'), nil
	}
	return nil, errEmptyExpr
}

func appendCanonicalJSONValue(b []byte, v any) ([]byte, error) {
	switch x := v.(type) {
	case nil:
		return append(b, "null"...), nil
	case string:
		return appendJSONString(b, x), nil
	case bool:
		return strconv.AppendBool(b, x), nil
	case int:
		return strconv.AppendInt(b, int64(x), 10), nil
	case int8:
		return strconv.AppendInt(b, int64(x), 10), nil
	case int16:
		return strconv.AppendInt(b, int64(x), 10), nil
	case int32:
		return strconv.AppendInt(b, int64(x), 10), nil
	case int64:
		return strconv.AppendInt(b, x, 10), nil
	case uint:
		return strconv.AppendUint(b, uint64(x), 10), nil
	case uint8:
		return strconv.AppendUint(b, uint64(x), 10), nil
	case uint16:
		return strconv.AppendUint(b, uint64(x), 10), nil
	case uint32:
		return strconv.AppendUint(b, uint64(x), 10), nil
	case uint64:
		return strconv.AppendUint(b, x, 10), nil
	case float32:
		return appendJSONFloat(b, float64(x), 32)
	case float64:
		return appendJSONFloat(b, x, 64)
	case json.Number:
		if !isValidJSONNumber(string(x)) {
			return nil, errors.New("terrascale: invalid json.Number " + strconv.Quote(string(x)))
		}
		return append(b, x...), nil
	case time.Time:
		return appendJSONString(b, FormatTime(x)), nil
	case *time.Time:
		if x == nil {
			return append(b, "null"...), nil
		}
		return appendJSONString(b, FormatTime(*x)), nil
	case []any:
		b = append(b, '[')
		for i, item := range x {
			if i > 0 {
				b = append(b, ',')
			}
			var err error
			if b, err = appendCanonicalJSONValue(b, item); err != nil {
				return nil, err
			}
		}
		return append(b, ']'), nil
	case []string:
		b = append(b, '[')
		for i, item := range x {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendJSONString(b, item)
		}
		return append(b, ']'), nil
	case map[string]any:
		if x == nil {
			return append(b, "null"...), nil
		}
		keys := make([]string, 0, len(x))
		for k := range x {
			keys = append(keys, k)
		}
		slices.Sort(keys)
		b = append(b, '{')
		for i, k := range keys {
			if i > 0 {
				b = append(b, ',')
			}
			b = appendJSONString(b, k)
			b = append(b, ':')
			var err error
			if b, err = appendCanonicalJSONValue(b, x[k]); err != nil {
				return nil, err
			}
		}
		return append(b, '}'), nil
	case json.RawMessage:
		if len(x) == 0 {
			return append(b, "null"...), nil
		}
		return appendCanonicalJSONBytes(b, x)
	}
	data, err := marshalJSON(v)
	if err != nil {
		return nil, err
	}
	return appendCanonicalJSONBytes(b, data)
}

func appendCanonicalJSONBytes(b, raw []byte) ([]byte, error) {
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.UseNumber()
	var decoded any
	if err := dec.Decode(&decoded); err != nil {
		return nil, err
	}
	return appendCanonicalJSONValue(b, decoded)
}

func shorthandFieldValid(s string) bool {
	return s != "" && !strings.ContainsRune(s, ',') && trimJSSpace(s) == s
}

func shorthandSelectParam(fields []string) (string, bool) {
	if len(fields) == 0 {
		return "", true
	}
	for _, f := range fields {
		if !shorthandFieldValid(f) {
			return "", false
		}
	}
	return joinComma(fields), true
}

func shorthandSortParam(sorts []SortSpec) (string, bool) {
	if len(sorts) == 0 {
		return "", true
	}
	size := len(sorts)
	for i := range sorts {
		f := sorts[i].Field
		if sorts[i].Expr != nil || !shorthandFieldValid(f) || strings.HasPrefix(f, "-") || strings.HasPrefix(f, "+") {
			return "", false
		}
		dir := normalizeSortDirection(sorts[i].Direction)
		if dir != Asc && dir != Desc {
			return "", false
		}
		size += len(f) + 1
	}
	var b strings.Builder
	b.Grow(size)
	for i := range sorts {
		if i > 0 {
			b.WriteByte(',')
		}
		if normalizeSortDirection(sorts[i].Direction) == Desc {
			b.WriteByte('-')
		}
		b.WriteString(sorts[i].Field)
	}
	return b.String(), true
}

func shorthandIncludeSpecsParam(specs []IncludeSpec) (string, bool) {
	if len(specs) == 0 {
		return "", true
	}
	size := len(specs)
	for i := range specs {
		s := &specs[i]
		if s.As != "" || s.Where != nil || len(s.Sort) > 0 || s.Limit != nil || len(s.Include) > 0 {
			return "", false
		}
		if !shorthandFieldValid(s.Relation) {
			return "", false
		}
		size += len(s.Relation)
	}
	var b strings.Builder
	b.Grow(size)
	for i := range specs {
		if i > 0 {
			b.WriteByte(',')
		}
		b.WriteString(specs[i].Relation)
	}
	return b.String(), true
}

func queryEscapeLen(s string) int {
	n := 0
	for i := 0; i < len(s); i++ {
		c := s[i]
		switch {
		case 'a' <= c && c <= 'z', 'A' <= c && c <= 'Z', '0' <= c && c <= '9', c == '-', c == '_', c == '.', c == '*', c == ' ':
			n++
		default:
			n += 3
		}
	}
	return n
}

func queryEncodedLen(q *queryParams) int {
	if q.empty() {
		return 0
	}
	n := 0
	for i := 0; i+1 < len(q.pairs); i += 2 {
		if i > 0 {
			n++
		}
		n += queryEscapeLen(q.pairs[i]) + 1 + queryEscapeLen(q.pairs[i+1])
	}
	return n
}

func buildCanonicalQueryParams(req *QueryRequest) (*queryParams, bool, error) {
	if len(req.SelectExprs) > 0 || filterHasArgs(req.Where) {
		return nil, false, nil
	}
	includeStr, ok := shorthandIncludeSpecsParam(req.Include)
	if !ok {
		return nil, false, nil
	}
	selectStr, ok := shorthandSelectParam(req.Select)
	if !ok {
		return nil, false, nil
	}
	sortStr, ok := shorthandSortParam(req.Sort)
	if !ok {
		return nil, false, nil
	}
	q := &queryParams{pairs: make([]string, 0, 16)}
	q.add("cursor", req.Cursor)
	q.add("include", includeStr)
	if req.IncludeTotal != nil && !*req.IncludeTotal {
		q.add("includeTotal", "false")
	}
	if req.Limit != nil && *req.Limit != defaultQueryLimit {
		q.addInt("limit", req.Limit)
	}
	if req.Offset != nil && *req.Offset != 0 {
		q.addInt("offset", req.Offset)
	}
	q.add("select", selectStr)
	q.add("sort", sortStr)
	if req.Where != nil {
		where, err := canonicalFilterParam(req.Where)
		if err != nil {
			return nil, false, err
		}
		q.add("where", where)
	}
	if queryEncodedLen(q) > maxGetQueryBytes {
		return nil, false, nil
	}
	return q, true, nil
}

func buildCanonicalSearchParams(query string, opts *SearchOptions, idsOnly bool) (*queryParams, bool, error) {
	var includeStr, selectStr string
	var ok bool
	if opts != nil {
		if opts.Vector != nil || filterHasArgs(opts.Where) {
			return nil, false, nil
		}
		if includeStr, ok = shorthandIncludeSpecsParam(opts.Include); !ok {
			return nil, false, nil
		}
		if selectStr, ok = shorthandSelectParam(opts.Select); !ok {
			return nil, false, nil
		}
	}
	q := &queryParams{pairs: make([]string, 0, 22)}
	if idsOnly {
		q.add("idsOnly", "true")
	}
	if opts != nil {
		q.add("include", includeStr)
		if opts.IncludeTotal != nil && !*opts.IncludeTotal {
			q.add("includeTotal", "false")
		}
		languages := make([]string, len(opts.Languages))
		for i, language := range opts.Languages {
			languages[i] = string(language)
		}
		q.add("languages", strings.Join(languages, ","))
		if opts.Limit != nil && *opts.Limit != defaultSearchLimit {
			q.addInt("limit", opts.Limit)
		}
		q.add("match", string(opts.Match))
		if opts.Offset != nil && *opts.Offset != 0 {
			q.addInt("offset", opts.Offset)
		}
	}
	q.pairs = append(q.pairs, "q", query)
	if opts != nil {
		if opts.Scores {
			q.add("scores", "true")
		}
		q.add("select", selectStr)
		if opts.Where != nil {
			where, err := canonicalFilterParam(opts.Where)
			if err != nil {
				return nil, false, err
			}
			q.add("where", where)
		}
	}
	if queryEncodedLen(q) > maxGetQueryBytes {
		return nil, false, nil
	}
	return q, true, nil
}

func buildCanonicalCountParams(where *FilterNode) (*queryParams, bool, error) {
	if where == nil {
		return nil, true, nil
	}
	if filterHasArgs(where) {
		return nil, false, nil
	}
	encoded, err := canonicalFilterParam(where)
	if err != nil {
		return nil, false, err
	}
	q := &queryParams{pairs: []string{"where", encoded}}
	if queryEncodedLen(q) > maxGetQueryBytes {
		return nil, false, nil
	}
	return q, true, nil
}
