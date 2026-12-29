package terrascale

import (
	"bytes"
	"context"
	"encoding/json"
	"math"
	"net/http"
	"slices"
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
	Match        SearchMatch
	Languages    []SearchLanguage
	Scores       bool
	Vector       *SearchVector
}

func ExpectedAt(t time.Time) string {
	return FormatTime(t)
}

type collectionPaths struct {
	docs, docsPrefix, query, count, agg, search string
	bulkInsert, bulkUpdate, bulkDelete, events  string
	dbKey                                       string
}

func newCollectionPaths(ref collRef) collectionPaths {
	if ref.err != nil {
		return collectionPaths{}
	}
	b := ref.base
	docs := b + "/documents"
	return collectionPaths{
		docs: docs, docsPrefix: docs + "/", query: b + "/query", count: b + "/count",
		agg: b + "/aggregate", search: b + "/search", bulkInsert: b + "/bulk/insert",
		bulkUpdate: b + "/bulk/update", bulkDelete: b + "/bulk/delete", events: b + "/events",
		dbKey: fastDatabaseRouteKey(b),
	}
}

type Collection[T any] struct {
	ref        collRef
	db         *Database
	name       string
	def        CollectionDef
	hasDef     bool
	createAt   string
	dbErr      error
	paths      collectionPaths
	queryRun   func(context.Context, QueryRequest) (*QueryResponse[T], error)
	queryWatch func(context.Context, *QueryBuilder[T], *LiveSessionOptions) (*LiveQuery, error)
}

func newCollection[T any](db *Database, name string, def *CollectionDef) *Collection[T] {
	c := &Collection[T]{db: db, name: name, ref: db.coll(name)}
	c.createAt, c.dbErr = db.path("collections")
	c.paths = newCollectionPaths(c.ref)
	c.queryRun = c.runQueryOrLenient
	c.queryWatch = c.LiveFromQuery
	if def != nil {
		c.def, c.hasDef = copyCollectionDef(*def), true
	}
	return c
}

func (c *Collection[T]) docPath(id string) (string, error) {
	if c.ref.err != nil {
		return "", c.ref.err
	}
	if len(id) > 0 && id != "." && id != ".." && isUnreservedSegment(id) {
		return c.paths.docsPrefix + id, nil
	}
	return c.ref.sub("documents", id)
}

func (c *Collection[T]) newCall(method, path string) *call {
	return &call{method: method, path: path, dbKey: c.paths.dbKey, dbKeySet: true, notGlobal: true, inferredProject: c.db.projectID == ""}
}

func copySchemaValue[T any](value *T) *T {
	if value == nil {
		return nil
	}
	return Ptr(*value)
}

func copyCollectionDef(def CollectionDef) CollectionDef {
	out := CollectionDef{Name: def.Name, Mode: def.Mode, Description: def.Description}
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

func (c *Collection[T]) Untyped() *Collection[Document] {
	out := &Collection[Document]{ref: c.ref, db: c.db, name: c.name, hasDef: c.hasDef, createAt: c.createAt, dbErr: c.dbErr, paths: c.paths}
	out.queryRun = out.runQueryOrLenient
	out.queryWatch = out.LiveFromQuery
	if c.hasDef {
		out.def = copyCollectionDef(c.def)
	}
	return out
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
	if c.ref.err != nil {
		return nil, c.ref.err
	}
	body, err := encodeDocument(doc, "Document")
	if err != nil {
		return nil, err
	}
	cl := c.newCall(http.MethodPost, c.paths.docs)
	cl.json = json.RawMessage(body)
	return fetchJSON[StoredDocument[T]](ctx, c.ref.t, cl)
}

func (c *Collection[T]) Get(ctx context.Context, id string, opts *GetOptions) (*StoredDocument[T], error) {
	path, err := c.docPath(id)
	if err != nil {
		return nil, err
	}
	if ctx == nil {
		ctx = context.Background()
	}
	if shouldBatchGet(c, ctx, id) {
		return getBatched(c, ctx, id, opts)
	}
	cl := c.newCall(http.MethodGet, path)
	cl.readToken, cl.readProject = true, c.db.projectID
	if opts != nil && (len(opts.Include) > 0 || len(opts.Select) > 0) {
		var q queryParams
		q.add("include", joinComma(opts.Include))
		q.add("select", joinComma(opts.Select))
		cl.query = &q
	}
	return fetchJSON[StoredDocument[T]](ctx, c.ref.t, cl)
}

const MaxGetManyIDs = 500

func (c *Collection[T]) GetMany(ctx context.Context, ids []string, opts *GetOptions) ([]*StoredDocument[T], error) {
	if len(ids) > MaxGetManyIDs {
		return nil, validationError("GetMany accepts up to " + strconv.Itoa(MaxGetManyIDs) + " non-empty document IDs.")
	}
	for _, id := range ids {
		if id == "" {
			return nil, validationError("GetMany accepts up to " + strconv.Itoa(MaxGetManyIDs) + " non-empty document IDs.")
		}
	}
	if len(ids) == 0 {
		return []*StoredDocument[T]{}, nil
	}
	seen := make(map[string]struct{}, len(ids))
	keys := make([]string, 0, len(ids))
	for _, id := range ids {
		if _, dup := seen[id]; !dup {
			seen[id] = struct{}{}
			keys = append(keys, id)
		}
	}
	slices.Sort(keys)
	values := make([]any, len(keys))
	for i, k := range keys {
		values[i] = k
	}
	where := In("id", values)
	req := QueryRequest{
		Where:        &where,
		Limit:        Int(len(keys)),
		IncludeTotal: Bool(false),
	}
	if opts != nil {
		if len(opts.Select) > 0 {
			req.Select = opts.Select
		}
		if len(opts.Include) > 0 {
			req.Include = make([]IncludeSpec, len(opts.Include))
			for i, rel := range opts.Include {
				req.Include[i] = IncludeSpec{Relation: rel}
			}
		}
	}
	resp, err := c.RunQuery(ctx, req)
	if err != nil {
		return nil, err
	}
	byID := make(map[string]*StoredDocument[T], len(resp.Items))
	for i := range resp.Items {
		byID[resp.Items[i].ID] = &resp.Items[i]
	}
	out := make([]*StoredDocument[T], len(ids))
	for i, id := range ids {
		out[i] = byID[id]
	}
	return out, nil
}

func listOptionsToQueryRequest(opts *ListOptions) QueryRequest {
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
	return req
}

func (c *Collection[T]) List(ctx context.Context, opts *ListOptions) (*QueryResponse[T], error) {
	return c.RunQuery(ctx, listOptionsToQueryRequest(opts))
}

func (c *Collection[T]) Count(ctx context.Context, where *FilterNode) (int64, error) {
	q, ok, err := buildCanonicalCountParams(where)
	if err != nil {
		return 0, err
	}
	if c.ref.err != nil {
		return 0, c.ref.err
	}
	if ok {
		var raw json.RawMessage
		cl := c.newCall(http.MethodGet, c.paths.count)
		cl.query, cl.readToken, cl.readProject = q, true, c.db.projectID
		if err := c.ref.t.do(ctx, cl, &raw); err != nil {
			return 0, err
		}
		return parseCountField(raw, "count")
	}
	body := struct {
		Where *FilterNode `json:"where,omitempty"`
	}{Where: where}
	var agg struct {
		Rows []json.RawMessage `json:"rows"`
	}
	cl := c.newCall(http.MethodPost, c.paths.agg)
	cl.json, cl.idem = &body, true
	if err := c.ref.t.do(ctx, cl, &agg); err != nil {
		return 0, err
	}
	if len(agg.Rows) == 0 {
		return 0, nil
	}
	return parseCountField(agg.Rows[0], "count")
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
	err := parseError("Expected a numeric \""+field+"\" in the count response.", 0, nil)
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
	expected, merged := "", patch
	var unset []string
	if opts != nil {
		expected, unset = opts.ExpectedUpdatedAt, opts.Unset
	}
	if len(unset) == 0 {
		if patch == nil {
			return nil, invalidDocumentError("Update patch must be a JSON object.")
		}
		if _, has := patch["$unset"]; has {
			var err error
			if merged, err = MergeUnsetPatch(patch, nil); err != nil {
				return nil, err
			}
		}
	} else {
		var err error
		if merged, err = MergeUnsetPatch(patch, unset); err != nil {
			return nil, err
		}
	}
	body, err := encodeDocument(merged, "Update patch")
	if err != nil {
		return nil, err
	}
	path, err := c.docPath(id)
	if err != nil {
		return nil, err
	}
	cl := c.newCall(http.MethodPatch, path)
	cl.query, cl.json = expectedQuery(expected), json.RawMessage(body)
	return fetchJSON[StoredDocument[T]](ctx, c.ref.t, cl)
}

func (c *Collection[T]) UnsetFields(ctx context.Context, id string, fields []string, opts *UpdateOptions) (*StoredDocument[T], error) {
	mergedOpts := UpdateOptions{}
	if opts != nil {
		mergedOpts.ExpectedUpdatedAt = opts.ExpectedUpdatedAt
		if len(opts.Unset) > 0 {
			mergedOpts.Unset = make([]string, 0, len(opts.Unset)+len(fields))
			mergedOpts.Unset = append(mergedOpts.Unset, opts.Unset...)
			mergedOpts.Unset = append(mergedOpts.Unset, fields...)
		} else {
			mergedOpts.Unset = fields
		}
	} else {
		mergedOpts.Unset = fields
	}
	return c.Update(ctx, id, Patch{}, &mergedOpts)
}

func (c *Collection[T]) UpdateStruct(ctx context.Context, id string, value T, opts *UpdateOptions) (*StoredDocument[T], error) {
	body, err := encodeDocument(value, "Update patch")
	if err != nil {
		return nil, err
	}
	if opts != nil && len(opts.Unset) > 0 {
		var patch Patch
		if err := unmarshalExact(body, &patch); err != nil {
			return nil, invalidDocumentError("Update patch could not be encoded as JSON: " + err.Error())
		}
		return c.Update(ctx, id, patch, opts)
	}
	expected := ""
	if opts != nil {
		expected = opts.ExpectedUpdatedAt
	}
	path, err := c.docPath(id)
	if err != nil {
		return nil, err
	}
	cl := c.newCall(http.MethodPatch, path)
	cl.query = expectedQuery(expected)
	cl.json = json.RawMessage(body)
	return fetchJSON[StoredDocument[T]](ctx, c.ref.t, cl)
}

func (c *Collection[T]) Upsert(ctx context.Context, id string, doc T, opts *WriteOptions) (*StoredDocument[T], error) {
	body, err := encodeDocument(doc, "Document")
	if err != nil {
		return nil, err
	}
	path, err := c.docPath(id)
	if err != nil {
		return nil, err
	}
	cl := c.newCall(http.MethodPut, path)
	cl.json, cl.idem = json.RawMessage(body), true
	if opts != nil {
		cl.query = expectedQuery(opts.ExpectedUpdatedAt)
		cl.idem = cl.query == nil
	}
	return fetchJSON[StoredDocument[T]](ctx, c.ref.t, cl)
}

func (c *Collection[T]) Delete(ctx context.Context, id string, opts *WriteOptions) (*DeletedResponse, error) {
	path, err := c.docPath(id)
	if err != nil {
		return nil, err
	}
	cl := c.newCall(http.MethodDelete, path)
	cl.idem = true
	if opts != nil {
		cl.query = expectedQuery(opts.ExpectedUpdatedAt)
		cl.idem = cl.query == nil
	}
	return fetchJSON[DeletedResponse](ctx, c.ref.t, cl)
}

const (
	MaxBulkDocuments   = 10000
	MaxBulkInsertBytes = 32 << 20
)

func (c *Collection[T]) BulkInsert(ctx context.Context, docs []T) (*BulkInsertResponse[T], error) {
	if len(docs) == 0 {
		return nil, validationError("documents must contain between 1 and " + strconv.Itoa(MaxBulkDocuments) + " documents.")
	}
	if len(docs) > MaxBulkDocuments {
		return nil, validationError("BulkInsert accepts at most " + strconv.Itoa(MaxBulkDocuments) + " documents per call; got " + strconv.Itoa(len(docs)) + ". Nothing was sent. Insert in chunks of at most " + strconv.Itoa(MaxBulkDocuments) + " and handle each chunk's result.")
	}
	if c.ref.err != nil {
		return nil, c.ref.err
	}
	buf, err := encodeBulkDocuments(docs)
	if err != nil {
		return nil, err
	}
	defer putBuffer(buf)
	cl := c.newCall(http.MethodPost, c.paths.bulkInsert)
	cl.json = json.RawMessage(buf.Bytes())
	return fetchJSON[BulkInsertResponse[T]](ctx, c.ref.t, cl)
}

func (c *Collection[T]) BulkUpdate(ctx context.Context, where FilterNode, set Patch) (*BulkWriteResponse, error) {
	setBody, err := encodeDocument(set, "Bulk update patch")
	if err != nil {
		return nil, err
	}
	if c.ref.err != nil {
		return nil, c.ref.err
	}
	b := make([]byte, 0, len(setBody)+128)
	b = append(b, `{"where":`...)
	if b, err = where.AppendJSON(b); err != nil {
		return nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	b = append(b, `,"set":`...)
	b = append(b, setBody...)
	b = append(b, '}')
	cl := c.newCall(http.MethodPost, c.paths.bulkUpdate)
	cl.json = json.RawMessage(b)
	return fetchJSON[BulkWriteResponse](ctx, c.ref.t, cl)
}

func (c *Collection[T]) BulkDelete(ctx context.Context, where FilterNode) (*BulkWriteResponse, error) {
	if c.ref.err != nil {
		return nil, c.ref.err
	}
	var err error
	b := make([]byte, 0, 128)
	b = append(b, `{"where":`...)
	if b, err = where.AppendJSON(b); err != nil {
		return nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	b = append(b, '}')
	cl := c.newCall(http.MethodPost, c.paths.bulkDelete)
	cl.json = json.RawMessage(b)
	return fetchJSON[BulkWriteResponse](ctx, c.ref.t, cl)
}

func normalizeQueryResponse[T any](resp *QueryResponse[T]) *QueryResponse[T] {
	if resp != nil && resp.Items == nil {
		resp.Items = []StoredDocument[T]{}
	}
	return resp
}

func (c *Collection[T]) Query() *QueryBuilder[T] {
	return NewBoundQueryBuilder[T](c.queryRun, c.queryWatch)
}

func (c *Collection[T]) RunQuery(ctx context.Context, req QueryRequest) (*QueryResponse[T], error) {
	q, ok, err := buildCanonicalQueryParams(&req)
	if err != nil {
		return nil, err
	}
	if c.ref.err != nil {
		return nil, c.ref.err
	}
	if ok {
		cl := c.newCall(http.MethodGet, c.paths.docs)
		cl.query, cl.readToken, cl.readProject = q, true, c.db.projectID
		resp, err := fetchJSON[QueryResponse[T]](ctx, c.ref.t, cl)
		return normalizeQueryResponse(resp), err
	}
	body, err := req.AppendJSON(make([]byte, 0, 256))
	if err != nil {
		return nil, invalidRequestError("Failed to encode request body: "+err.Error(), err)
	}
	cl := c.newCall(http.MethodPost, c.paths.query)
	cl.json, cl.idem = json.RawMessage(body), true
	resp, err := fetchJSON[QueryResponse[T]](ctx, c.ref.t, cl)
	return normalizeQueryResponse(resp), err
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

const (
	maxAggregateLimit       = 10000
	aggregateNumbersIgnored = "The server ignored numbers: Text, so whole results could be rounded. Every server must run a version that supports it."
	aggregateExplainIgnored = "The server ignored explain: true. Every server must run a version that supports it."
	aggregateLimitIgnored   = "The server returned more aggregate rows than requested limit. Every server must run a version that supports it."
)

func (c *Collection[T]) Aggregate(ctx context.Context, req AggregateRequest) (*AggregateResponse, error) {
	if req.Limit != nil && (*req.Limit < 1 || *req.Limit > maxAggregateLimit) {
		return nil, validationError("limit must be between 1 and " + strconv.Itoa(maxAggregateLimit) + ".")
	}
	if c.ref.err != nil {
		return nil, c.ref.err
	}
	normalized := normalizeAggregate(req)
	cl := c.newCall(http.MethodPost, c.paths.agg)
	cl.json = &normalized
	cl.idem = true
	answer, err := fetchJSON[AggregateResponse](ctx, c.ref.t, cl)
	if err != nil {
		return nil, err
	}
	return checkAggregateAnswer(req, answer)
}

func checkAggregateAnswer(req AggregateRequest, answer *AggregateResponse) (*AggregateResponse, error) {
	if req.Numbers == AggregateNumbersText && answer.Numbers != AggregateNumbersText {
		return nil, NewSdkError(KindParse, CodeAggregateOptionIgnored, aggregateNumbersIgnored, 0, nil)
	}
	if req.Explain && answer.Plan == nil {
		return nil, NewSdkError(KindParse, CodeAggregateOptionIgnored, aggregateExplainIgnored, 0, nil)
	}
	if req.Limit != nil && len(answer.Rows) > *req.Limit {
		return nil, NewSdkError(KindParse, CodeAggregateOptionIgnored, aggregateLimitIgnored, 0, nil)
	}
	return answer, nil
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

func (c *Collection[T]) Subscribe(ctx context.Context, opts *SubscribeOptions) (*CollectionSubscription[T], error) {
	if c.ref.err != nil {
		return nil, c.ref.err
	}
	return subscribeTo[T](ctx, c.ref.t, c.paths.events, opts, true)
}

func (c *Collection[T]) Create(ctx context.Context) (*CollectionDefinition, error) {
	if c.dbErr != nil {
		return nil, c.dbErr
	}
	req := c.ToCreateRequest()
	return fetchJSON[CollectionDefinition](ctx, c.ref.t, &call{method: http.MethodPost, path: c.createAt, json: &req})
}

func encodeBulkDocuments[T any](docs []T) (*bytes.Buffer, error) {
	buf := getBuffer()
	hint := len(docs)*128 + 16
	if hint > 256<<10 {
		hint = 256 << 10
	}
	buf.Grow(hint)
	buf.WriteString(`{"documents":[`)
	for i := range docs {
		if i > 0 {
			buf.WriteByte(',')
		}
		encoded, err := marshalJSON(docs[i])
		if err != nil {
			putBuffer(buf)
			return nil, invalidDocumentError("Each bulk insert document could not be encoded as JSON: " + err.Error())
		}
		if firstJSONByte(encoded) != '{' {
			putBuffer(buf)
			return nil, invalidDocumentError("Each bulk insert document must be a JSON object.")
		}
		buf.Write(encoded)
		if buf.Len()+2 > MaxBulkInsertBytes {
			putBuffer(buf)
			return nil, validationError("BulkInsert payload exceeds the " + strconv.Itoa(MaxBulkInsertBytes) + "-byte limit.")
		}
	}
	buf.WriteString(`]}`)
	return buf, nil
}
