package wire

import "encoding/json"

type DbInsertInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Id *string `json:"id,omitempty"`
	Data json.RawMessage `json:"data"`
}

type DbInsertOutput struct {
	Id string `json:"id"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	Data json.RawMessage `json:"data"`
}

type DbGetInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Id string `json:"id"`
	Select *[]string `json:"select,omitempty"`
	Include *[]json.RawMessage `json:"include,omitempty"`
}

type DbGetOutputValue struct {
	Id string `json:"id"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	Data json.RawMessage `json:"data"`
}

type DbGetOutput = *DbGetOutputValue

type DbGetManyInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Ids []string `json:"ids"`
	Select *[]string `json:"select,omitempty"`
	Include *[]json.RawMessage `json:"include,omitempty"`
}

type DbGetManyOutputItemValue struct {
	Id string `json:"id"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	Data json.RawMessage `json:"data"`
}

type DbGetManyOutput = []*DbGetManyOutputItemValue

type DbQueryInputSortItem struct {
	Field string `json:"field"`
	Direction *string `json:"direction,omitempty"`
}

type DbQueryInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Select *[]string `json:"select,omitempty"`
	Include *[]json.RawMessage `json:"include,omitempty"`
	Where *json.RawMessage `json:"where,omitempty"`
	Sort *[]DbQueryInputSortItem `json:"sort,omitempty"`
	Limit *int64 `json:"limit,omitempty"`
	Offset *int64 `json:"offset,omitempty"`
	Cursor *string `json:"cursor,omitempty"`
	Total *bool `json:"total,omitempty"`
	IncludeTotal *bool `json:"includeTotal,omitempty"`
}

type DbQueryOutputItemsItem struct {
	Id string `json:"id"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	Data json.RawMessage `json:"data"`
}

type DbQueryOutput struct {
	Items []DbQueryOutputItemsItem `json:"items"`
	Total *int64 `json:"total,omitempty"`
	Limit int64 `json:"limit"`
	Offset int64 `json:"offset"`
	NextCursor *string `json:"nextCursor,omitempty"`
}

type DbSearchInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Query string `json:"query"`
	Select *[]string `json:"select,omitempty"`
	Include *[]json.RawMessage `json:"include,omitempty"`
	Where *json.RawMessage `json:"where,omitempty"`
	Limit *int64 `json:"limit,omitempty"`
	Offset *int64 `json:"offset,omitempty"`
	IncludeTotal *bool `json:"includeTotal,omitempty"`
}

type DbSearchOutputItemsItem struct {
	Id string `json:"id"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	Data json.RawMessage `json:"data"`
}

type DbSearchOutput struct {
	Items []DbSearchOutputItemsItem `json:"items"`
	Total *int64 `json:"total,omitempty"`
	Limit int64 `json:"limit"`
	Offset int64 `json:"offset"`
	NextCursor *string `json:"nextCursor,omitempty"`
}

type DbAggregateInputMetricsItem struct {
	Function string `json:"function"`
	Field *string `json:"field,omitempty"`
	Expr *json.RawMessage `json:"expr,omitempty"`
	As string `json:"as"`
}

type DbAggregateInputSortItem struct {
	Field string `json:"field"`
	Direction *string `json:"direction,omitempty"`
}

type DbAggregateInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Where *json.RawMessage `json:"where,omitempty"`
	GroupBy *[]json.RawMessage `json:"groupBy,omitempty"`
	Metrics *[]DbAggregateInputMetricsItem `json:"metrics,omitempty"`
	Explain *bool `json:"explain,omitempty"`
	Numbers *string `json:"numbers,omitempty"`
	Having *json.RawMessage `json:"having,omitempty"`
	Sort *[]DbAggregateInputSortItem `json:"sort,omitempty"`
	Limit *int64 `json:"limit,omitempty"`
	Cursor *string `json:"cursor,omitempty"`
}

type DbAggregateOutput struct {
	Rows []json.RawMessage `json:"rows"`
	Plan *json.RawMessage `json:"plan,omitempty"`
	NextCursor *string `json:"nextCursor,omitempty"`
}

type DbVectorSearchInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Field string `json:"field"`
	Vector []float64 `json:"vector"`
	Where *json.RawMessage `json:"where,omitempty"`
	Limit *int64 `json:"limit,omitempty"`
}

type DbVectorSearchOutputItemsItem struct {
	Id string `json:"id"`
	Score float64 `json:"score"`
}

type DbVectorSearchOutput struct {
	Items []DbVectorSearchOutputItemsItem `json:"items"`
}

type DbUpdateInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Id string `json:"id"`
	Data json.RawMessage `json:"data"`
	Replace *bool `json:"replace,omitempty"`
	ExpectedUpdatedAt *string `json:"expectedUpdatedAt,omitempty"`
}

type DbUpdateOutput struct {
	Id string `json:"id"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	Data json.RawMessage `json:"data"`
}

type DbUpsertInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Id string `json:"id"`
	Data json.RawMessage `json:"data"`
	ExpectedUpdatedAt *string `json:"expectedUpdatedAt,omitempty"`
}

type DbUpsertOutput struct {
	Id string `json:"id"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	Data json.RawMessage `json:"data"`
}

type DbDeleteInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Id string `json:"id"`
	ExpectedUpdatedAt *string `json:"expectedUpdatedAt,omitempty"`
}

type DbDeleteOutput struct {
	Deleted bool `json:"deleted"`
}

type DbBulkInsertInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Items []json.RawMessage `json:"items"`
}

type DbBulkInsertOutput struct {
	Count int64 `json:"count"`
	Ids []string `json:"ids"`
}

type DbBulkUpdateInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Where json.RawMessage `json:"where"`
	Data json.RawMessage `json:"data"`
}

type DbBulkUpdateOutput struct {
	Count int64 `json:"count"`
}

type DbBulkDeleteInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Where json.RawMessage `json:"where"`
}

type DbBulkDeleteOutput struct {
	Count int64 `json:"count"`
}

type DbTransactionInputOperationsItem struct {
	Op string `json:"op"`
	Collection string `json:"collection"`
	Id *string `json:"id,omitempty"`
	Data *json.RawMessage `json:"data,omitempty"`
	ExpectedUpdatedAt *string `json:"expectedUpdatedAt,omitempty"`
	IfUpdatedAt *string `json:"ifUpdatedAt,omitempty"`
	IfExists *bool `json:"ifExists,omitempty"`
}

type DbTransactionInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	Operations []DbTransactionInputOperationsItem `json:"operations"`
	ReturnDocuments *bool `json:"returnDocuments,omitempty"`
}

type DbTransactionOutputResultsItemDocumentValue struct {
	Id string `json:"id"`
	CreatedAt string `json:"createdAt"`
	UpdatedAt string `json:"updatedAt"`
	Data json.RawMessage `json:"data"`
}

type DbTransactionOutputResultsItem struct {
	Op string `json:"op"`
	Collection string `json:"collection"`
	Id string `json:"id"`
	Missing *bool `json:"missing,omitempty"`
	UpdatedAt *string `json:"updatedAt,omitempty"`
	Document *DbTransactionOutputResultsItemDocumentValue `json:"document,omitempty"`
}

type DbTransactionOutput struct {
	Results []DbTransactionOutputResultsItem `json:"results"`
}

type DbTenantInput struct {
	Op string `json:"op"`
	Database *string `json:"database,omitempty"`
	ExternalId *string `json:"externalId,omitempty"`
}

type DbTenantOutput struct {
	TenantId string `json:"tenantId"`
	ExternalId string `json:"externalId"`
	Database string `json:"database"`
}

type FilesPutInput struct {
	Op string `json:"op"`
	Bucket string `json:"bucket"`
	Key string `json:"key"`
	ContentType *string `json:"contentType,omitempty"`
	IfNoneMatch *json.RawMessage `json:"ifNoneMatch,omitempty"`
}

type FilesPutOutput struct {
	Key string `json:"key"`
	SizeBytes int64 `json:"sizeBytes"`
	Sha256 string `json:"sha256"`
	ContentType string `json:"contentType"`
	Etag string `json:"etag"`
	UpdatedAt string `json:"updatedAt"`
}
