package terrascale

type Document = map[string]any

type Patch = map[string]any

func Ptr[T any](v T) *T {
	return &v
}

func Bool(v bool) *bool {
	return &v
}

func Int(v int) *int {
	return &v
}

type CollectionMode string

const (
	ModeSchemaless CollectionMode = "Schemaless"
	ModeSchema     CollectionMode = "Schema"
	ModeHybrid     CollectionMode = "Hybrid"
)

type FieldType string

const (
	FieldText     FieldType = "Text"
	FieldWhole    FieldType = "Whole"
	FieldReal     FieldType = "Real"
	FieldBool     FieldType = "Bool"
	FieldDateTime FieldType = "DateTime"
	FieldJSON     FieldType = "Json"
	FieldRef      FieldType = "Ref"
)

type OnDeleteAction string

const (
	OnDeleteRestrict OnDeleteAction = "Restrict"
	OnDeleteCascade  OnDeleteAction = "Cascade"
	OnDeleteSetNull  OnDeleteAction = "SetNull"
)

type SortDirection string

const (
	Asc  SortDirection = "Asc"
	Desc SortDirection = "Desc"
)

type AggregateFunction string

const (
	AggCount AggregateFunction = "Count"
	AggSum   AggregateFunction = "Sum"
	AggAvg   AggregateFunction = "Avg"
	AggMin   AggregateFunction = "Min"
	AggMax   AggregateFunction = "Max"
)

type TransactionOpKind string

const (
	TxCreate  TransactionOpKind = "Create"
	TxUpdate  TransactionOpKind = "Update"
	TxUpsert  TransactionOpKind = "Upsert"
	TxDelete  TransactionOpKind = "Delete"
	TxEnqueue TransactionOpKind = "Enqueue"
	TxAck     TransactionOpKind = "Ack"
	TxPublish TransactionOpKind = "Publish"
	TxCheck   TransactionOpKind = "Check"
)

type StoredDocument[T any] struct {
	ID        string   `json:"id"`
	CreatedAt string   `json:"createdAt"`
	UpdatedAt string   `json:"updatedAt"`
	Data      T        `json:"data"`
	Score     *float64 `json:"score,omitempty"`
}

type QueryResponse[T any] struct {
	Items      []StoredDocument[T] `json:"items"`
	Total      int64               `json:"total"`
	Limit      int                 `json:"limit"`
	Offset     int                 `json:"offset"`
	NextCursor string              `json:"nextCursor,omitempty"`
}

type SortSpec struct {
	Field     string        `json:"field"`
	Direction SortDirection `json:"direction,omitempty"`
	Expr      *Expr         `json:"expr,omitempty"`
}

type IncludeSpec struct {
	Relation string        `json:"relation"`
	As       string        `json:"as,omitempty"`
	Where    *FilterNode   `json:"where,omitempty"`
	Sort     []SortSpec    `json:"sort,omitempty"`
	Limit    *int          `json:"limit,omitempty"`
	Include  []IncludeSpec `json:"include,omitempty"`
}

type QueryRequest struct {
	Where        *FilterNode   `json:"where,omitempty"`
	Sort         []SortSpec    `json:"sort,omitempty"`
	Include      []IncludeSpec `json:"include,omitempty"`
	Select       []string      `json:"select,omitempty"`
	Limit        *int          `json:"limit,omitempty"`
	Offset       *int          `json:"offset,omitempty"`
	Cursor       string        `json:"cursor,omitempty"`
	IncludeTotal *bool         `json:"includeTotal,omitempty"`
	SelectExprs  []SelectExpr  `json:"-"`
}

type AggregateMetric struct {
	As       string            `json:"as"`
	Function AggregateFunction `json:"function"`
	Field    string            `json:"field,omitempty"`
	Expr     *Expr             `json:"expr,omitempty"`
}

type AggregateRequest struct {
	Where   *FilterNode       `json:"where,omitempty"`
	GroupBy []string          `json:"groupBy,omitempty"`
	Metrics []AggregateMetric `json:"metrics,omitempty"`
	Explain bool              `json:"explain,omitempty"`
	Numbers AggregateNumbers  `json:"numbers,omitempty"`
	Groups  []AggregateGroup  `json:"-"`
	Having  *FilterNode       `json:"having,omitempty"`
	Sort    []SortSpec        `json:"sort,omitempty"`
	Limit   *int              `json:"limit,omitempty"`
	Cursor  string            `json:"cursor,omitempty"`
}

type AggregateNumbers string

const (
	AggregateNumbersJSON AggregateNumbers = "Json"
	AggregateNumbersText AggregateNumbers = "Text"
)

type QueryPlan struct {
	Access   string  `json:"access"`
	Index    *string `json:"index"`
	Covering bool    `json:"covering"`
	Sorted   bool    `json:"sorted"`
	Warning  *string `json:"warning"`
	Summary  string  `json:"summary"`
}

type AggregateResponse struct {
	Rows       []map[string]any `json:"rows"`
	Numbers    AggregateNumbers `json:"numbers,omitempty"`
	Plan       *QueryPlan       `json:"plan,omitempty"`
	NextCursor string           `json:"nextCursor,omitempty"`
}

type SearchRequest struct {
	Query        string           `json:"query"`
	Limit        *int             `json:"limit,omitempty"`
	Offset       *int             `json:"offset,omitempty"`
	Where        *FilterNode      `json:"where,omitempty"`
	Include      []IncludeSpec    `json:"include,omitempty"`
	Select       []string         `json:"select,omitempty"`
	IncludeTotal *bool            `json:"includeTotal,omitempty"`
	Match        SearchMatch      `json:"match,omitempty"`
	Languages    []SearchLanguage `json:"languages,omitempty"`
	Scores       bool             `json:"scores,omitempty"`
	IDsOnly      bool             `json:"idsOnly,omitempty"`
	Vector       *SearchVector    `json:"vector,omitempty"`
}

type SearchMatch string

const (
	MatchAll SearchMatch = "all"
	MatchAny SearchMatch = "any"
)

type SearchLanguage string

const (
	LanguagePortuguese SearchLanguage = "pt"
	LanguageEnglish    SearchLanguage = "en"
)

type SearchVector struct {
	Field  string    `json:"field"`
	Vector []float64 `json:"vector"`
}

type SearchHit struct {
	ID    string  `json:"id"`
	Score float64 `json:"score"`
}

type SearchHits struct {
	Items  []SearchHit `json:"items"`
	Total  int64       `json:"total"`
	Limit  int         `json:"limit"`
	Offset int         `json:"offset"`
}

type TransactionOperation struct {
	Op          TransactionOpKind `json:"op"`
	Collection  string            `json:"collection"`
	ID          string            `json:"id,omitempty"`
	Data        any               `json:"data,omitempty"`
	IfExists    bool              `json:"ifExists,omitempty"`
	IfUpdatedAt string            `json:"ifUpdatedAt,omitempty"`
}

type TransactionRequest struct {
	ReturnDocuments *bool                  `json:"returnDocuments,omitempty"`
	Operations      []TransactionOperation `json:"operations"`
	Prepare         []TransactionOperation `json:"prepare,omitempty"`
	CommitTicket    string                 `json:"commitTicket,omitempty"`
}

type TransactionResultItem struct {
	UpdatedAt  string                    `json:"updatedAt,omitempty"`
	Op         TransactionOpKind         `json:"op"`
	Collection string                    `json:"collection"`
	ID         string                    `json:"id"`
	Document   *StoredDocument[Document] `json:"document,omitempty"`
	Missing    bool                      `json:"missing,omitempty"`
}

type TransactionResponse struct {
	Results   []TransactionResultItem `json:"results"`
	Committed *bool                   `json:"committed,omitempty"`
}

type DeletedResponse struct {
	ID      string `json:"id"`
	Deleted bool   `json:"deleted"`
}

type BulkInsertResponse[T any] struct {
	Items []StoredDocument[T] `json:"items"`
	Count int                 `json:"count"`
}

type BulkWriteResponse struct {
	Matched  int      `json:"matched"`
	Affected int      `json:"affected"`
	IDs      []string `json:"ids"`
}

type CountDocumentsResponse struct {
	Count *float64 `json:"count"`
}

type FieldDefinition struct {
	Name          string         `json:"name"`
	Type          FieldType      `json:"type"`
	Required      bool           `json:"required,omitempty"`
	Unique        bool           `json:"unique,omitempty"`
	RefCollection string         `json:"refCollection,omitempty"`
	OnDelete      OnDeleteAction `json:"onDelete,omitempty"`
	DefaultValue  *string        `json:"defaultValue,omitempty"`
	Searchable    bool           `json:"searchable,omitempty"`
	Min           *float64       `json:"min,omitempty"`
	Max           *float64       `json:"max,omitempty"`
	MinLength     *int           `json:"minLength,omitempty"`
	MaxLength     *int           `json:"maxLength,omitempty"`
	AllowedValues []string       `json:"allowedValues,omitempty"`
}

type RelationDefinition struct {
	Name             string `json:"name"`
	TargetCollection string `json:"targetCollection"`
	LocalField       string `json:"localField"`
	TargetField      string `json:"targetField,omitempty"`
	Many             bool   `json:"many,omitempty"`
}

type IndexDefinition struct {
	Name   string   `json:"name"`
	Fields []string `json:"fields"`
	Unique bool     `json:"unique,omitempty"`
}

type BulkCreateCollectionsResponse struct {
	Created  []CollectionDefinition `json:"created"`
	Existing []CollectionDefinition `json:"existing"`
}

type CollectionDefinition struct {
	Name        string               `json:"name"`
	Mode        CollectionMode       `json:"mode"`
	Description string               `json:"description,omitempty"`
	Fields      []FieldDefinition    `json:"fields"`
	Indexes     []IndexDefinition    `json:"indexes"`
	Relations   []RelationDefinition `json:"relations"`
}

type CreateCollectionRequest struct {
	Name        string               `json:"name"`
	Mode        CollectionMode       `json:"mode,omitempty"`
	Description string               `json:"description,omitempty"`
	Fields      []FieldDefinition    `json:"fields,omitempty"`
	Indexes     []IndexDefinition    `json:"indexes,omitempty"`
	Relations   []RelationDefinition `json:"relations,omitempty"`
}

type IndexInfo struct {
	Name     string   `json:"name"`
	Fields   []string `json:"fields"`
	Unique   bool     `json:"unique"`
	Implicit bool     `json:"implicit"`
}

type ChangeEventType string

const (
	EventInsert   ChangeEventType = "insert"
	EventUpdate   ChangeEventType = "update"
	EventDelete   ChangeEventType = "delete"
	EventOverflow ChangeEventType = "overflow"
)

type CollectionChangeEvent[T any] struct {
	EventID         string          `json:"eventId"`
	Seq             int64           `json:"seq"`
	HLC             string          `json:"hlc"`
	OpID            string          `json:"opId"`
	OriginNode      string          `json:"originNode"`
	EventType       ChangeEventType `json:"eventType"`
	Database        string          `json:"database"`
	Collection      string          `json:"collection"`
	DocumentID      string          `json:"documentId"`
	Document        *T              `json:"document,omitempty"`
	Timestamp       string          `json:"timestamp"`
	OverflowReason  string          `json:"overflowReason,omitempty"`
	DocumentOmitted string          `json:"documentOmitted,omitempty"`
}
