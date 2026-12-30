package ts

import (
	"encoding/json"
	"iter"
)

type FilterOp string

const (
	OpEq            FilterOp = "Eq"
	OpNeq           FilterOp = "Neq"
	OpGt            FilterOp = "Gt"
	OpGte           FilterOp = "Gte"
	OpLt            FilterOp = "Lt"
	OpLte           FilterOp = "Lte"
	OpIn            FilterOp = "In"
	OpNotIn         FilterOp = "NotIn"
	OpContains      FilterOp = "Contains"
	OpIContains     FilterOp = "IContains"
	OpStartsWith    FilterOp = "StartsWith"
	OpEndsWith      FilterOp = "EndsWith"
	OpArrayContains FilterOp = "ArrayContains"
	OpIsNull        FilterOp = "IsNull"
	OpExists        FilterOp = "Exists"
	OpAnd           FilterOp = "And"
	OpOr            FilterOp = "Or"
	OpNot           FilterOp = "Not"
)

type Filter struct {
	Op       FilterOp `json:"op"`
	Field    string   `json:"field,omitempty"`
	Value    any      `json:"value,omitempty"`
	Children []Filter `json:"children,omitempty"`
	hasValue bool
}

func (f Filter) MarshalJSON() ([]byte, error) {
	m := map[string]any{"op": f.Op}
	if f.Field != "" {
		m["field"] = f.Field
	}
	if f.hasValue || f.Value != nil {
		m["value"] = f.Value
	}
	if len(f.Children) > 0 {
		m["children"] = f.Children
	}
	return json.Marshal(m)
}

func Eq(field string, value any) Filter {
	return Filter{Op: OpEq, Field: field, Value: value, hasValue: true}
}
func Neq(field string, value any) Filter {
	return Filter{Op: OpNeq, Field: field, Value: value, hasValue: true}
}
func Gt(field string, value any) Filter {
	return Filter{Op: OpGt, Field: field, Value: value, hasValue: true}
}
func Gte(field string, value any) Filter {
	return Filter{Op: OpGte, Field: field, Value: value, hasValue: true}
}
func Lt(field string, value any) Filter {
	return Filter{Op: OpLt, Field: field, Value: value, hasValue: true}
}
func Lte(field string, value any) Filter {
	return Filter{Op: OpLte, Field: field, Value: value, hasValue: true}
}
func In(field string, values any) Filter {
	return Filter{Op: OpIn, Field: field, Value: values, hasValue: true}
}
func NotIn(field string, values any) Filter {
	return Filter{Op: OpNotIn, Field: field, Value: values, hasValue: true}
}
func Contains(field, value string) Filter {
	return Filter{Op: OpContains, Field: field, Value: value, hasValue: true}
}
func IContains(field, value string) Filter {
	return Filter{Op: OpIContains, Field: field, Value: value, hasValue: true}
}
func StartsWith(field, value string) Filter {
	return Filter{Op: OpStartsWith, Field: field, Value: value, hasValue: true}
}
func EndsWith(field, value string) Filter {
	return Filter{Op: OpEndsWith, Field: field, Value: value, hasValue: true}
}
func IsNull(field string, v bool) Filter {
	return Filter{Op: OpIsNull, Field: field, Value: v, hasValue: true}
}
func Exists(field string, v bool) Filter {
	return Filter{Op: OpExists, Field: field, Value: v, hasValue: true}
}
func And(children ...Filter) Filter { return Filter{Op: OpAnd, Children: children} }
func Or(children ...Filter) Filter  { return Filter{Op: OpOr, Children: children} }
func Not(child Filter) Filter       { return Filter{Op: OpNot, Children: []Filter{child}} }

type SortDirection string

const (
	Asc  SortDirection = "Asc"
	Desc SortDirection = "Desc"
)

type SortSpec struct {
	Field     string        `json:"field"`
	Direction SortDirection `json:"direction,omitempty"`
}

type Doc[T any] struct {
	ID        string `json:"id"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	Data      T      `json:"data"`
}

type Page[T any] struct {
	Items      []Doc[T] `json:"items"`
	NextCursor string   `json:"nextCursor,omitempty"`
	Total      *int64   `json:"total,omitempty"`
}

type Patch = map[string]any

type ReadOptions struct {
	Select  []string
	Include []any
}

type UpdateOptions struct {
	Replace           bool
	ExpectedUpdatedAt string
}

type BulkInsertResult struct {
	Count int      `json:"count"`
	IDs   []string `json:"ids"`
}

type BulkCountResult struct {
	Count int `json:"count"`
}

type DeleteResult struct {
	Deleted bool `json:"deleted"`
}

type TenantBinding struct {
	TenantID   string `json:"tenantId"`
	ExternalID string `json:"externalId"`
	Database   string `json:"database"`
}

type TransactionOpKind string

const (
	TxCreate TransactionOpKind = "Create"
	TxUpdate TransactionOpKind = "Update"
	TxUpsert TransactionOpKind = "Upsert"
	TxDelete TransactionOpKind = "Delete"
)

type TransactionOp struct {
	Op                TransactionOpKind `json:"op"`
	Collection        string            `json:"collection"`
	ID                string            `json:"id,omitempty"`
	Data              any               `json:"data,omitempty"`
	ExpectedUpdatedAt string            `json:"expectedUpdatedAt,omitempty"`
}

type TransactionResult struct {
	Results []json.RawMessage `json:"results"`
}

type VectorHit struct {
	ID    string  `json:"id"`
	Score float64 `json:"score"`
}

type VectorSearchResult struct {
	Items []VectorHit `json:"items"`
}

type AggregateRequest struct {
	Where   *Filter `json:"where,omitempty"`
	GroupBy []any   `json:"groupBy,omitempty"`
	Metrics []any   `json:"metrics,omitempty"`
	Having  *Filter `json:"having,omitempty"`
	Sort    []any   `json:"sort,omitempty"`
	Limit   *int    `json:"limit,omitempty"`
	Numbers string  `json:"numbers,omitempty"`
	Explain bool    `json:"explain,omitempty"`
}

type AggregateResult struct {
	Rows []map[string]any `json:"rows"`
	Plan json.RawMessage  `json:"plan,omitempty"`
}

type Database struct {
	binding string
}

func DB(binding string) *Database {
	return &Database{binding: binding}
}

func MainDB() *Database {
	return &Database{binding: "main"}
}

func TenantDB() *Database {
	return &Database{binding: "tenant"}
}

func (d *Database) Binding() string {
	if d == nil || d.binding == "" {
		return "main"
	}
	return d.binding
}

func (d *Database) SelectTenant(externalID string) (*TenantBinding, error) {
	fields := map[string]any{"database": d.Binding()}
	if externalID != "" {
		fields["externalId"] = externalID
	}
	res, _, err := callHost[TenantBinding](ModuleDB, withOp("tenant", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (d *Database) Transaction(ops []TransactionOp, returnDocuments bool) (*TransactionResult, error) {
	fields := map[string]any{
		"database":        d.Binding(),
		"operations":      ops,
		"returnDocuments": returnDocuments,
	}
	res, _, err := callHost[TransactionResult](ModuleDB, withOp("transaction", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

type Collection[T any] struct {
	database string
	name     string
}

func CollectionOf[T any](name string) *Collection[T] {
	return &Collection[T]{database: "main", name: name}
}

func CollectionIn[T any](db *Database, name string) *Collection[T] {
	binding := "main"
	if db != nil {
		binding = db.Binding()
	}
	return &Collection[T]{database: binding, name: name}
}

func (c *Collection[T]) Name() string     { return c.name }
func (c *Collection[T]) Database() string { return c.database }

func (c *Collection[T]) baseFields() map[string]any {
	return map[string]any{
		"database":   c.database,
		"collection": c.name,
	}
}

func (c *Collection[T]) Get(id string, opts *ReadOptions) (*Doc[T], error) {
	fields := c.baseFields()
	fields["id"] = id
	if opts != nil {
		if len(opts.Select) > 0 {
			fields["select"] = opts.Select
		}
		if len(opts.Include) > 0 {
			fields["include"] = opts.Include
		}
	}
	doc, _, err := callHostPtr[Doc[T]](ModuleDB, withOp("get", fields), nil)
	return doc, err
}

func (c *Collection[T]) GetMany(ids []string, opts *ReadOptions) ([]*Doc[T], error) {
	fields := c.baseFields()
	fields["ids"] = ids
	if opts != nil {
		if len(opts.Select) > 0 {
			fields["select"] = opts.Select
		}
		if len(opts.Include) > 0 {
			fields["include"] = opts.Include
		}
	}
	docs, _, err := callHost[[]*Doc[T]](ModuleDB, withOp("getMany", fields), nil)
	return docs, err
}

func (c *Collection[T]) Insert(data T) (*Doc[T], error) {
	return c.InsertWithID("", data)
}

func (c *Collection[T]) InsertWithID(id string, data T) (*Doc[T], error) {
	fields := c.baseFields()
	fields["data"] = data
	if id != "" {
		fields["id"] = id
	}
	doc, _, err := callHost[Doc[T]](ModuleDB, withOp("insert", fields), nil)
	if err != nil {
		return nil, err
	}
	return &doc, nil
}

func (c *Collection[T]) Update(id string, patch Patch, opts *UpdateOptions) (*Doc[T], error) {
	fields := c.baseFields()
	fields["id"] = id
	fields["data"] = patch
	if opts != nil {
		if opts.Replace {
			fields["replace"] = true
		}
		if opts.ExpectedUpdatedAt != "" {
			fields["expectedUpdatedAt"] = opts.ExpectedUpdatedAt
		}
	}
	doc, _, err := callHost[Doc[T]](ModuleDB, withOp("update", fields), nil)
	if err != nil {
		return nil, err
	}
	return &doc, nil
}

func (c *Collection[T]) Replace(id string, data T, expectedUpdatedAt string) (*Doc[T], error) {
	fields := c.baseFields()
	fields["id"] = id
	fields["data"] = data
	fields["replace"] = true
	if expectedUpdatedAt != "" {
		fields["expectedUpdatedAt"] = expectedUpdatedAt
	}
	doc, _, err := callHost[Doc[T]](ModuleDB, withOp("update", fields), nil)
	if err != nil {
		return nil, err
	}
	return &doc, nil
}

func (c *Collection[T]) Upsert(id string, data T, expectedUpdatedAt string) (*Doc[T], error) {
	fields := c.baseFields()
	fields["id"] = id
	fields["data"] = data
	if expectedUpdatedAt != "" {
		fields["expectedUpdatedAt"] = expectedUpdatedAt
	}
	doc, _, err := callHost[Doc[T]](ModuleDB, withOp("upsert", fields), nil)
	if err != nil {
		return nil, err
	}
	return &doc, nil
}

func (c *Collection[T]) Delete(id string, expectedUpdatedAt string) (bool, error) {
	fields := c.baseFields()
	fields["id"] = id
	if expectedUpdatedAt != "" {
		fields["expectedUpdatedAt"] = expectedUpdatedAt
	}
	res, _, err := callHost[DeleteResult](ModuleDB, withOp("delete", fields), nil)
	if err != nil {
		return false, err
	}
	return res.Deleted, nil
}

func (c *Collection[T]) BulkInsert(items []T) (*BulkInsertResult, error) {
	fields := c.baseFields()
	fields["items"] = items
	res, _, err := callHost[BulkInsertResult](ModuleDB, withOp("bulkInsert", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (c *Collection[T]) BulkUpdate(where Filter, patch Patch) (int, error) {
	fields := c.baseFields()
	fields["where"] = where
	fields["data"] = patch
	res, _, err := callHost[BulkCountResult](ModuleDB, withOp("bulkUpdate", fields), nil)
	if err != nil {
		return 0, err
	}
	return res.Count, nil
}

func (c *Collection[T]) BulkDelete(where Filter) (int, error) {
	fields := c.baseFields()
	fields["where"] = where
	res, _, err := callHost[BulkCountResult](ModuleDB, withOp("bulkDelete", fields), nil)
	if err != nil {
		return 0, err
	}
	return res.Count, nil
}

func (c *Collection[T]) Aggregate(req AggregateRequest) (*AggregateResult, error) {
	fields := c.baseFields()
	if req.Where != nil {
		fields["where"] = req.Where
	}
	if len(req.GroupBy) > 0 {
		fields["groupBy"] = req.GroupBy
	}
	if len(req.Metrics) > 0 {
		fields["metrics"] = req.Metrics
	}
	if req.Having != nil {
		fields["having"] = req.Having
	}
	if len(req.Sort) > 0 {
		fields["sort"] = req.Sort
	}
	if req.Limit != nil {
		fields["limit"] = *req.Limit
	}
	if req.Numbers != "" {
		fields["numbers"] = req.Numbers
	}
	if req.Explain {
		fields["explain"] = true
	}
	res, _, err := callHost[AggregateResult](ModuleDB, withOp("aggregate", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (c *Collection[T]) Search(query string, where *Filter, limit int, includeTotal bool) (*Page[T], error) {
	fields := c.baseFields()
	fields["query"] = query
	if where != nil {
		fields["where"] = where
	}
	if limit > 0 {
		fields["limit"] = limit
	}
	fields["includeTotal"] = includeTotal
	res, _, err := callHost[Page[T]](ModuleDB, withOp("search", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (c *Collection[T]) VectorSearch(field string, vector []float64, limit int, where *Filter) (*VectorSearchResult, error) {
	fields := c.baseFields()
	fields["field"] = field
	fields["vector"] = vector
	if limit > 0 {
		fields["limit"] = limit
	}
	if where != nil {
		fields["where"] = where
	}
	res, _, err := callHost[VectorSearchResult](ModuleDB, withOp("vectorSearch", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

type QueryBuilder[T any] struct {
	col          *Collection[T]
	where        *Filter
	sort         []SortSpec
	limit        int
	cursor       string
	selectFields []string
	include      []any
	total        bool
}

func (c *Collection[T]) Query() QueryBuilder[T] {
	return QueryBuilder[T]{col: c}
}

func (q QueryBuilder[T]) Where(f Filter) QueryBuilder[T] {
	next := q
	if next.where == nil {
		cp := f
		next.where = &cp
	} else {
		combined := And(*next.where, f)
		next.where = &combined
	}
	return next
}

func (q QueryBuilder[T]) WhereEq(field string, value any) QueryBuilder[T] {
	return q.Where(Eq(field, value))
}

func (q QueryBuilder[T]) Sort(field string, dir SortDirection) QueryBuilder[T] {
	next := q
	sorts := make([]SortSpec, len(q.sort), len(q.sort)+1)
	copy(sorts, q.sort)
	sorts = append(sorts, SortSpec{Field: field, Direction: dir})
	next.sort = sorts
	return next
}

func (q QueryBuilder[T]) Limit(n int) QueryBuilder[T] {
	next := q
	next.limit = n
	return next
}

func (q QueryBuilder[T]) Cursor(cursor string) QueryBuilder[T] {
	next := q
	next.cursor = cursor
	return next
}

func (q QueryBuilder[T]) Select(fields ...string) QueryBuilder[T] {
	next := q
	cp := make([]string, len(fields))
	copy(cp, fields)
	next.selectFields = cp
	return next
}

func (q QueryBuilder[T]) Include(specs ...any) QueryBuilder[T] {
	next := q
	cp := make([]any, len(specs))
	copy(cp, specs)
	next.include = cp
	return next
}

func (q QueryBuilder[T]) IncludeTotal(v bool) QueryBuilder[T] {
	next := q
	next.total = v
	return next
}

func (q QueryBuilder[T]) Run() (*Page[T], error) {
	fields := q.col.baseFields()
	if q.where != nil {
		fields["where"] = q.where
	}
	if len(q.sort) > 0 {
		fields["sort"] = q.sort
	}
	if q.limit > 0 {
		fields["limit"] = q.limit
	}
	if q.cursor != "" {
		fields["cursor"] = q.cursor
	}
	if len(q.selectFields) > 0 {
		fields["select"] = q.selectFields
	}
	if len(q.include) > 0 {
		fields["include"] = q.include
	}
	if q.total {
		fields["total"] = true
	}
	page, _, err := callHost[Page[T]](ModuleDB, withOp("query", fields), nil)
	if err != nil {
		return nil, err
	}
	return &page, nil
}

func (q QueryBuilder[T]) First() (*Doc[T], error) {
	page, err := q.Limit(1).Run()
	if err != nil {
		return nil, err
	}
	if len(page.Items) == 0 {
		return nil, nil
	}
	doc := page.Items[0]
	return &doc, nil
}

func (q QueryBuilder[T]) Pages() iter.Seq2[*Page[T], error] {
	return func(yield func(*Page[T], error) bool) {
		q := q
		for {
			page, err := q.Run()
			if !yield(page, err) || err != nil || page.NextCursor == "" {
				return
			}
			q = q.Cursor(page.NextCursor)
		}
	}
}

func (c *Collection[T]) DeleteOp(id string) TransactionOp {
	return TransactionOp{Op: TxDelete, Collection: c.Name(), ID: id}
}

func (c *Collection[T]) UpsertOp(id string, data T) TransactionOp {
	return TransactionOp{Op: TxUpsert, Collection: c.Name(), ID: id, Data: data}
}

type AggregateMetric struct {
	Function string `json:"function"`
	As       string `json:"as"`
	Field    string `json:"field,omitempty"`
}

func CountMetric(alias string) AggregateMetric {
	return AggregateMetric{Function: "Count", As: alias}
}
