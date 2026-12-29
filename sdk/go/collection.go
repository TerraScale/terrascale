package terrascale

import (
	"context"
	"encoding/json"
	"math"
	"net/http"
	"strconv"
	"strings"
	"time"
)

type GetOptions struct {
	Include []string
	Select  []string
}

type WriteOptions struct {
	ExpectedUpdatedAt string
}

type UpdateOptions struct {
	Unset             []string
	ExpectedUpdatedAt string
}

type ListOptions struct {
	Limit        *int
	Offset       *int
	Cursor       string
	IncludeTotal *bool
	Sort         []SortSpec
	Include      []string
	Select       []string
	Where        *FilterNode
}

type SearchOptions struct {
	Limit        *int
	Offset       *int
	Where        *FilterNode
	Include      []IncludeSpec
	Select       []string
	IncludeTotal *bool
}

func ExpectedAt(t time.Time) string {
	return FormatTime(t)
}

type Collection[T any] struct {
	ref      collRef
	db       *Database
	name     string
	def      CollectionDef
	hasDef   bool
	createAt string
	dbErr    error
}

func newCollection[T any](db *Database, name string, def *CollectionDef) *Collection[T] {
	c := &Collection[T]{db: db, name: name}
	c.ref = db.coll(name)
	c.createAt, c.dbErr = db.path("collections")
	if def != nil {
		c.def = copyCollectionDef(*def)
		c.hasDef = true
	}
	return c
}

func copySchemaValue[T any](value *T) *T {
	if value == nil {
		return nil
	}
	return Ptr(*value)
}

func copyCollectionDef(def CollectionDef) CollectionDef {
	out := CollectionDef{Name: def.Name, Mode: def.Mode}
	if def.Fields != nil {
		out.Fields = append([]NamedField(nil), def.Fields...)
		for i := range out.Fields {
			spec := &out.Fields[i].Spec
			spec.IsRequired = copySchemaValue(spec.IsRequired)
			spec.IsUnique = copySchemaValue(spec.IsUnique)
			spec.IsSearchable = copySchemaValue(spec.IsSearchable)
			spec.DefaultValue = copySchemaValue(spec.DefaultValue)
			spec.MinValue = copySchemaValue(spec.MinValue)
			spec.MaxValue = copySchemaValue(spec.MaxValue)
			spec.MinLen = copySchemaValue(spec.MinLen)
			spec.MaxLen = copySchemaValue(spec.MaxLen)
			spec.Allowed = schemaStrings(spec.Allowed)
		}
	}
	if def.Relations != nil {
		out.Relations = append([]NamedRelation(nil), def.Relations...)
		for i := range out.Relations {
			spec := &out.Relations[i].Spec
			spec.Many = copySchemaValue(spec.Many)
		}
	}
	if def.Indexes != nil {
		out.Indexes = append([]IndexSpec(nil), def.Indexes...)
		for i := range out.Indexes {
			spec := &out.Indexes[i]
			spec.Fields = schemaStrings(spec.Fields)
			spec.Unique = copySchemaValue(spec.Unique)
		}
	}
	return out
}

func (db *Database) Collection(name string) *Collection[Document] {
	return newCollection[Document](db, name, nil)
}

func CollectionOf[T any](db *Database, name string) *Collection[T] {
	return newCollection[T](db, name, nil)
}

func CollectionFromDef[T any](db *Database, def CollectionDef) *Collection[T] {
	return newCollection[T](db, def.Name, &def)
}

func (c *Collection[T]) Name() string {
	return c.name
}

func (c *Collection[T]) ProjectID() string {
	return c.db.projectID
}

func (c *Collection[T]) Database() string {
	return c.db.name
}

func (c *Collection[T]) Definition() (CollectionDef, bool) {
	if !c.hasDef {
		return CollectionDef{}, false
	}
	return copyCollectionDef(c.def), true
}

func (c *Collection[T]) ToCreateRequest() CreateCollectionRequest {
	if !c.hasDef {
		return CreateCollectionRequest{Name: c.name, Mode: ModeSchemaless}
	}
	return c.def.ToCreateRequest()
}

func expectedQuery(value string) *queryParams {
	if value == "" {
		return nil
	}
	return &queryParams{pairs: []string{"expectedUpdatedAt", value}}
}

func filterParam(where *FilterNode) (string, error) {
	data, err := where.AppendJSON(make([]byte, 0, 96))
	if err != nil {
		return "", invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	return string(data), nil
}

func sortParam(sorts []SortSpec) string {
	if len(sorts) == 0 {
		return ""
	}
	size := len(sorts)
	for i := range sorts {
		size += len(sorts[i].Field) + 1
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
	return b.String()
}

func (c *Collection[T]) Insert(ctx context.Context, doc T) (*StoredDocument[T], error) {
	body, err := encodeDocument(doc, "Document")
	if err != nil {
		return nil, err
	}
	path, err := c.ref.sub("documents")
	if err != nil {
		return nil, err
	}
	return fetchJSON[StoredDocument[T]](ctx, c.ref.t, &call{method: http.MethodPost, path: path, json: json.RawMessage(body)})
}

func (c *Collection[T]) Get(ctx context.Context, id string, opts *GetOptions) (*StoredDocument[T], error) {
	path, err := c.ref.sub("documents", id)
	if err != nil {
		return nil, err
	}
	cl := &call{method: http.MethodGet, path: path, readToken: true, readProject: c.db.projectID}
	if opts != nil {
		var q queryParams
		q.add("include", joinComma(opts.Include))
		q.add("select", joinComma(opts.Select))
		cl.query = &q
	}
	return fetchJSON[StoredDocument[T]](ctx, c.ref.t, cl)
}

func (c *Collection[T]) List(ctx context.Context, opts *ListOptions) (*QueryResponse[T], error) {
	var req QueryRequest
	if opts != nil {
		req.Limit = opts.Limit
		req.Offset = opts.Offset
		req.Cursor = opts.Cursor
		req.IncludeTotal = opts.IncludeTotal
		req.Sort = opts.Sort
		req.Select = opts.Select
		req.Where = opts.Where
		if len(opts.Include) > 0 {
			req.Include = make([]IncludeSpec, len(opts.Include))
			for i, rel := range opts.Include {
				req.Include[i] = IncludeSpec{Relation: rel}
			}
		}
	}
	return c.RunQuery(ctx, req)
}

func (c *Collection[T]) Count(ctx context.Context, where *FilterNode) (int64, error) {
	q, ok, err := buildCanonicalCountParams(where)
	if err != nil {
		return 0, err
	}
	if ok {
		path, err := c.ref.sub("count")
		if err != nil {
			return 0, err
		}
		var raw json.RawMessage
		cl := &call{method: http.MethodGet, path: path, query: q, readToken: true, readProject: c.db.projectID}
		if err := c.ref.t.do(ctx, cl, &raw); err != nil {
			return 0, err
		}
		return parseCountField(raw, "count")
	}
	path, err := c.ref.sub("query")
	if err != nil {
		return 0, err
	}
	req := QueryRequest{Where: where, Limit: Int(1), IncludeTotal: Bool(true)}
	body, err := req.AppendJSON(make([]byte, 0, 256))
	if err != nil {
		return 0, invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	var raw json.RawMessage
	if err := c.ref.t.do(ctx, &call{method: http.MethodPost, path: path, json: json.RawMessage(body), idem: true}, &raw); err != nil {
		return 0, err
	}
	return parseCountField(raw, "total")
}

func parseCountField(raw json.RawMessage, field string) (int64, error) {
	if firstJSONByte(raw) == '{' {
		var body map[string]json.RawMessage
		if json.Unmarshal(raw, &body) == nil {
			if n, ok := countNumber(body[field]); ok {
				return n, nil
			}
		}
	}
	err := parseError("Expected a numeric \"count\" in the count response.", 0, nil)
	err.Body = append([]byte(nil), raw...)
	return 0, err
}

func countNumber(raw json.RawMessage) (int64, bool) {
	c := firstJSONByte(raw)
	if c != '-' && (c < '0' || c > '9') {
		return 0, false
	}
	text := strings.TrimSpace(string(raw))
	if n, err := strconv.ParseInt(text, 10, 64); err == nil {
		return n, true
	}
	f, err := strconv.ParseFloat(text, 64)
	if err != nil || math.IsNaN(f) || math.IsInf(f, 0) {
		return 0, false
	}
	switch {
	case f >= math.MaxInt64:
		return math.MaxInt64, true
	case f <= math.MinInt64:
		return math.MinInt64, true
	}
	return int64(f), true
}

func (c *Collection[T]) Update(ctx context.Context, id string, patch Patch, opts *UpdateOptions) (*StoredDocument[T], error) {
	var unset []string
	expected := ""
	if opts != nil {
		unset = opts.Unset
		expected = opts.ExpectedUpdatedAt
	}
	merged, err := MergeUnsetPatch(patch, unset)
	if err != nil {
		return nil, err
	}
	body, err := encodeDocument(merged, "Update patch")
	if err != nil {
		return nil, err
	}
	path, err := c.ref.sub("documents", id)
	if err != nil {
		return nil, err
	}
	return fetchJSON[StoredDocument[T]](ctx, c.ref.t, &call{method: http.MethodPatch, path: path, query: expectedQuery(expected), json: json.RawMessage(body)})
}

func (c *Collection[T]) Upsert(ctx context.Context, id string, doc T, opts *WriteOptions) (*StoredDocument[T], error) {
	body, err := encodeDocument(doc, "Document")
	if err != nil {
		return nil, err
	}
	path, err := c.ref.sub("documents", id)
	if err != nil {
		return nil, err
	}
	cl := &call{method: http.MethodPut, path: path, json: json.RawMessage(body), idem: true}
	if opts != nil {
		cl.query = expectedQuery(opts.ExpectedUpdatedAt)
		cl.idem = cl.query == nil
	}
	return fetchJSON[StoredDocument[T]](ctx, c.ref.t, cl)
}

func (c *Collection[T]) Delete(ctx context.Context, id string, opts *WriteOptions) (*DeletedResponse, error) {
	path, err := c.ref.sub("documents", id)
	if err != nil {
		return nil, err
	}
	cl := &call{method: http.MethodDelete, path: path, idem: true}
	if opts != nil {
		cl.query = expectedQuery(opts.ExpectedUpdatedAt)
		cl.idem = cl.query == nil
	}
	return fetchJSON[DeletedResponse](ctx, c.ref.t, cl)
}

const MaxBulkDocuments = 10000

func (c *Collection[T]) BulkInsert(ctx context.Context, docs []T) (*BulkInsertResponse[T], error) {
	if len(docs) == 0 {
		return nil, validationError("documents must contain between 1 and " + strconv.Itoa(MaxBulkDocuments) + " documents.")
	}
	if len(docs) > MaxBulkDocuments {
		return nil, validationError("BulkInsert accepts at most " + strconv.Itoa(MaxBulkDocuments) + " documents per call; got " + strconv.Itoa(len(docs)) + ". Nothing was sent. Insert in chunks of at most " + strconv.Itoa(MaxBulkDocuments) + " and handle each chunk's result.")
	}
	path, err := c.ref.sub("bulk", "insert")
	if err != nil {
		return nil, err
	}
	body, err := encodeBulkDocuments(docs)
	if err != nil {
		return nil, err
	}
	return fetchJSON[BulkInsertResponse[T]](ctx, c.ref.t, &call{method: http.MethodPost, path: path, json: body})
}

func (c *Collection[T]) BulkUpdate(ctx context.Context, where FilterNode, set Patch) (*BulkWriteResponse, error) {
	setBody, err := encodeDocument(set, "Bulk update patch")
	if err != nil {
		return nil, err
	}
	path, err := c.ref.sub("bulk", "update")
	if err != nil {
		return nil, err
	}
	b := make([]byte, 0, len(setBody)+128)
	b = append(b, `{"where":`...)
	if b, err = where.AppendJSON(b); err != nil {
		return nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	b = append(b, `,"set":`...)
	b = append(b, setBody...)
	b = append(b, '}')
	return fetchJSON[BulkWriteResponse](ctx, c.ref.t, &call{method: http.MethodPost, path: path, json: json.RawMessage(b)})
}

func (c *Collection[T]) BulkDelete(ctx context.Context, where FilterNode) (*BulkWriteResponse, error) {
	path, err := c.ref.sub("bulk", "delete")
	if err != nil {
		return nil, err
	}
	b := make([]byte, 0, 128)
	b = append(b, `{"where":`...)
	if b, err = where.AppendJSON(b); err != nil {
		return nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	b = append(b, '}')
	return fetchJSON[BulkWriteResponse](ctx, c.ref.t, &call{method: http.MethodPost, path: path, json: json.RawMessage(b)})
}

func (c *Collection[T]) Query() *QueryBuilder[T] {
	return NewBoundQueryBuilder[T](c.RunQuery, c.LiveFromQuery)
}

func (c *Collection[T]) RunQuery(ctx context.Context, req QueryRequest) (*QueryResponse[T], error) {
	q, ok, err := buildCanonicalQueryParams(&req)
	if err != nil {
		return nil, err
	}
	if ok {
		path, err := c.ref.sub("documents")
		if err != nil {
			return nil, err
		}
		return fetchJSON[QueryResponse[T]](ctx, c.ref.t, &call{method: http.MethodGet, path: path, query: q, readToken: true, readProject: c.db.projectID})
	}
	path, err := c.ref.sub("query")
	if err != nil {
		return nil, err
	}
	body, err := req.AppendJSON(make([]byte, 0, 256))
	if err != nil {
		return nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	return fetchJSON[QueryResponse[T]](ctx, c.ref.t, &call{method: http.MethodPost, path: path, json: json.RawMessage(body), idem: true})
}

func normalizeAggregate(req AggregateRequest) AggregateRequest {
	for i := range req.Metrics {
		m := req.Metrics[i]
		if Metric(m.As, m.Function, m.Field).Function == m.Function {
			continue
		}
		metrics := make([]AggregateMetric, len(req.Metrics))
		for j, mm := range req.Metrics {
			metrics[j] = mm
			metrics[j].Function = Metric(mm.As, mm.Function, mm.Field).Function
		}
		req.Metrics = metrics
		break
	}
	return req
}

func (c *Collection[T]) Aggregate(ctx context.Context, req AggregateRequest) (*AggregateResponse, error) {
	path, err := c.ref.sub("aggregate")
	if err != nil {
		return nil, err
	}
	normalized := normalizeAggregate(req)
	answer, err := fetchJSON[AggregateResponse](ctx, c.ref.t, &call{method: http.MethodPost, path: path, json: &normalized, idem: true})
	if err != nil {
		return nil, err
	}
	return checkAggregateAnswer(req, answer)
}

const (
	aggregateNumbersIgnored = "The server ignored numbers: Text, so whole results could be rounded. Every server must run a version that supports it."
	aggregateExplainIgnored = "The server ignored explain: true. Every server must run a version that supports it."
)

func checkAggregateAnswer(req AggregateRequest, answer *AggregateResponse) (*AggregateResponse, error) {
	if req.Numbers == AggregateNumbersText && answer.Numbers != AggregateNumbersText {
		return nil, NewSdkError(KindParse, CodeAggregateOptionIgnored, aggregateNumbersIgnored, 0, nil)
	}
	if req.Explain && answer.Plan == nil {
		return nil, NewSdkError(KindParse, CodeAggregateOptionIgnored, aggregateExplainIgnored, 0, nil)
	}
	return answer, nil
}

func (c *Collection[T]) Search(ctx context.Context, query string, opts *SearchOptions) (*QueryResponse[T], error) {
	path, err := c.ref.sub("search")
	if err != nil {
		return nil, err
	}
	q, ok, err := buildCanonicalSearchParams(query, opts)
	if err != nil {
		return nil, err
	}
	if ok {
		return fetchJSON[QueryResponse[T]](ctx, c.ref.t, &call{method: http.MethodGet, path: path, query: q, readToken: true, readProject: c.db.projectID})
	}
	req := &SearchRequest{Query: query}
	if opts != nil {
		req.Limit = opts.Limit
		req.Offset = opts.Offset
		req.Where = opts.Where
		req.IncludeTotal = opts.IncludeTotal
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
	return fetchJSON[QueryResponse[T]](ctx, c.ref.t, &call{method: http.MethodPost, path: path, json: req, idem: true})
}

func (c *Collection[T]) Subscribe(ctx context.Context, opts *SubscribeOptions) (*CollectionSubscription[T], error) {
	path, err := c.ref.sub("events")
	if err != nil {
		return nil, err
	}
	return subscribeTo[T](ctx, c.ref.t, path, opts, true)
}

func (c *Collection[T]) Create(ctx context.Context) (*CollectionDefinition, error) {
	if c.dbErr != nil {
		return nil, c.dbErr
	}
	req := c.ToCreateRequest()
	return fetchJSON[CollectionDefinition](ctx, c.ref.t, &call{method: http.MethodPost, path: c.createAt, json: &req})
}

func encodeBulkDocuments[T any](docs []T) (json.RawMessage, error) {
	buf := getBuffer()
	defer putBuffer(buf)
	buf.WriteString(`{"documents":[`)
	enc := json.NewEncoder(buf)
	enc.SetEscapeHTML(false)
	for i := range docs {
		if i > 0 {
			buf.WriteByte(',')
		}
		start := buf.Len()
		if err := enc.Encode(docs[i]); err != nil {
			return nil, invalidDocumentError("Each bulk insert document could not be encoded as JSON: " + err.Error())
		}
		if firstJSONByte(buf.Bytes()[start:]) != '{' {
			return nil, invalidDocumentError("Each bulk insert document must be a JSON object.")
		}
		if n := buf.Len(); n > start && buf.Bytes()[n-1] == '\n' {
			buf.Truncate(n - 1)
		}
	}
	buf.WriteString(`]}`)
	out := make([]byte, buf.Len())
	copy(out, buf.Bytes())
	return out, nil
}
