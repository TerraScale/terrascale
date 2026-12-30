#nullable enable
using System.Text.Json;
using System.Text.Json.Serialization;
namespace TerraScale.Guest.Wire;

public sealed record DbInsertInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("id")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Id { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

public sealed record DbInsertOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("createdAt")] public required string CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

public sealed record DbGetInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("select")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Select { get; init; }
    [JsonPropertyName("include")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement[]? Include { get; init; }
}

public sealed record DbGetOutputValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("createdAt")] public required string CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

[JsonConverter(typeof(WireConverter<DbGetOutput, DbGetOutputValue?>))] public sealed record DbGetOutput(DbGetOutputValue? Value) : IWire<DbGetOutput, DbGetOutputValue?> { public static DbGetOutput From(DbGetOutputValue? value) => new(value); }

public sealed record DbGetManyInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("ids")] public required string[] Ids { get; init; }
    [JsonPropertyName("select")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Select { get; init; }
    [JsonPropertyName("include")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement[]? Include { get; init; }
}

public sealed record DbGetManyOutputItemValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("createdAt")] public required string CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

[JsonConverter(typeof(WireConverter<DbGetManyOutput, DbGetManyOutputItemValue?[]>))] public sealed record DbGetManyOutput(DbGetManyOutputItemValue?[] Value) : IWire<DbGetManyOutput, DbGetManyOutputItemValue?[]> { public static DbGetManyOutput From(DbGetManyOutputItemValue?[] value) => new(value); }

public sealed record DbQueryInputSortItem {
    [JsonPropertyName("field")] public required string Field { get; init; }
    [JsonPropertyName("direction")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Direction { get; init; }
}

public sealed record DbQueryInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("select")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Select { get; init; }
    [JsonPropertyName("include")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement[]? Include { get; init; }
    [JsonPropertyName("where")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Where { get; init; }
    [JsonPropertyName("sort")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DbQueryInputSortItem[]? Sort { get; init; }
    [JsonPropertyName("limit")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Limit { get; init; }
    [JsonPropertyName("offset")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Offset { get; init; }
    [JsonPropertyName("cursor")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Cursor { get; init; }
    [JsonPropertyName("total")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Total { get; init; }
    [JsonPropertyName("includeTotal")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? IncludeTotal { get; init; }
}

public sealed record DbQueryOutputItemsItem {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("createdAt")] public required string CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

public sealed record DbQueryOutput {
    [JsonPropertyName("items")] public required DbQueryOutputItemsItem[] Items { get; init; }
    [JsonPropertyName("total")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Total { get; init; }
    [JsonPropertyName("limit")] public required long Limit { get; init; }
    [JsonPropertyName("offset")] public required long Offset { get; init; }
    [JsonPropertyName("nextCursor")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NextCursor { get; init; }
}

public sealed record DbSearchInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("query")] public required string Query { get; init; }
    [JsonPropertyName("select")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Select { get; init; }
    [JsonPropertyName("include")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement[]? Include { get; init; }
    [JsonPropertyName("where")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Where { get; init; }
    [JsonPropertyName("limit")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Limit { get; init; }
    [JsonPropertyName("offset")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Offset { get; init; }
    [JsonPropertyName("includeTotal")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? IncludeTotal { get; init; }
}

public sealed record DbSearchOutputItemsItem {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("createdAt")] public required string CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

public sealed record DbSearchOutput {
    [JsonPropertyName("items")] public required DbSearchOutputItemsItem[] Items { get; init; }
    [JsonPropertyName("total")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Total { get; init; }
    [JsonPropertyName("limit")] public required long Limit { get; init; }
    [JsonPropertyName("offset")] public required long Offset { get; init; }
    [JsonPropertyName("nextCursor")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NextCursor { get; init; }
}

public sealed record DbAggregateInputMetricsItem {
    [JsonPropertyName("function")] public required string Function { get; init; }
    [JsonPropertyName("field")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Field { get; init; }
    [JsonPropertyName("expr")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Expr { get; init; }
    [JsonPropertyName("as")] public required string As { get; init; }
}

public sealed record DbAggregateInputSortItem {
    [JsonPropertyName("field")] public required string Field { get; init; }
    [JsonPropertyName("direction")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Direction { get; init; }
}

public sealed record DbAggregateInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("where")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Where { get; init; }
    [JsonPropertyName("groupBy")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement[]? GroupBy { get; init; }
    [JsonPropertyName("metrics")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DbAggregateInputMetricsItem[]? Metrics { get; init; }
    [JsonPropertyName("explain")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Explain { get; init; }
    [JsonPropertyName("numbers")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Numbers { get; init; }
    [JsonPropertyName("having")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Having { get; init; }
    [JsonPropertyName("sort")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DbAggregateInputSortItem[]? Sort { get; init; }
    [JsonPropertyName("limit")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Limit { get; init; }
    [JsonPropertyName("cursor")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Cursor { get; init; }
}

public sealed record DbAggregateOutput {
    [JsonPropertyName("rows")] public required JsonElement[] Rows { get; init; }
    [JsonPropertyName("plan")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Plan { get; init; }
    [JsonPropertyName("nextCursor")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NextCursor { get; init; }
}

public sealed record DbVectorSearchInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("field")] public required string Field { get; init; }
    [JsonPropertyName("vector")] public required double[] Vector { get; init; }
    [JsonPropertyName("where")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Where { get; init; }
    [JsonPropertyName("limit")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Limit { get; init; }
}

public sealed record DbVectorSearchOutputItemsItem {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("score")] public required double Score { get; init; }
}

public sealed record DbVectorSearchOutput {
    [JsonPropertyName("items")] public required DbVectorSearchOutputItemsItem[] Items { get; init; }
}

public sealed record DbUpdateInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
    [JsonPropertyName("replace")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Replace { get; init; }
    [JsonPropertyName("expectedUpdatedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ExpectedUpdatedAt { get; init; }
}

public sealed record DbUpdateOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("createdAt")] public required string CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

public sealed record DbUpsertInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
    [JsonPropertyName("expectedUpdatedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ExpectedUpdatedAt { get; init; }
}

public sealed record DbUpsertOutput {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("createdAt")] public required string CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

public sealed record DbDeleteInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("expectedUpdatedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ExpectedUpdatedAt { get; init; }
}

public sealed record DbDeleteOutput {
    [JsonPropertyName("deleted")] public required bool Deleted { get; init; }
}

public sealed record DbBulkInsertInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("items")] public required JsonElement[] Items { get; init; }
}

public sealed record DbBulkInsertOutput {
    [JsonPropertyName("count")] public required long Count { get; init; }
    [JsonPropertyName("ids")] public required string[] Ids { get; init; }
}

public sealed record DbBulkUpdateInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("where")] public required JsonElement Where { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

public sealed record DbBulkUpdateOutput {
    [JsonPropertyName("count")] public required long Count { get; init; }
}

public sealed record DbBulkDeleteInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("where")] public required JsonElement Where { get; init; }
}

public sealed record DbBulkDeleteOutput {
    [JsonPropertyName("count")] public required long Count { get; init; }
}

public sealed record DbTransactionInputOperationsItem {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("id")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Id { get; init; }
    [JsonPropertyName("data")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Data { get; init; }
    [JsonPropertyName("expectedUpdatedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ExpectedUpdatedAt { get; init; }
    [JsonPropertyName("ifUpdatedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? IfUpdatedAt { get; init; }
    [JsonPropertyName("ifExists")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? IfExists { get; init; }
}

public sealed record DbTransactionInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("operations")] public required DbTransactionInputOperationsItem[] Operations { get; init; }
    [JsonPropertyName("returnDocuments")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ReturnDocuments { get; init; }
}

public sealed record DbTransactionOutputResultsItemDocumentValue {
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("createdAt")] public required string CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
    [JsonPropertyName("data")] public required JsonElement Data { get; init; }
}

public sealed record DbTransactionOutputResultsItem {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("collection")] public required string Collection { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("missing")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Missing { get; init; }
    [JsonPropertyName("updatedAt")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? UpdatedAt { get; init; }
    [JsonPropertyName("document")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DbTransactionOutputResultsItemDocumentValue? Document { get; init; }
}

public sealed record DbTransactionOutput {
    [JsonPropertyName("results")] public required DbTransactionOutputResultsItem[] Results { get; init; }
}

public sealed record DbTenantInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("database")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Database { get; init; }
    [JsonPropertyName("externalId")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ExternalId { get; init; }
}

public sealed record DbTenantOutput {
    [JsonPropertyName("tenantId")] public required string TenantId { get; init; }
    [JsonPropertyName("externalId")] public required string ExternalId { get; init; }
    [JsonPropertyName("database")] public required string Database { get; init; }
}

public sealed record FilesPutInput {
    [JsonPropertyName("op")] public required string Op { get; init; }
    [JsonPropertyName("bucket")] public required string Bucket { get; init; }
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("contentType")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ContentType { get; init; }
    [JsonPropertyName("ifNoneMatch")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? IfNoneMatch { get; init; }
}

public sealed record FilesPutOutput {
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("sizeBytes")] public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    [JsonPropertyName("contentType")] public required string ContentType { get; init; }
    [JsonPropertyName("etag")] public required string Etag { get; init; }
    [JsonPropertyName("updatedAt")] public required string UpdatedAt { get; init; }
}

public interface IWire<TWire, T> { T Value { get; } static abstract TWire From(T value); }
public sealed class WireConverter<TWire, T> : JsonConverter<TWire> where TWire : IWire<TWire, T>
{
    public override TWire Read(ref Utf8JsonReader reader, System.Type type, JsonSerializerOptions options)
        => TWire.From(JsonSerializer.Deserialize<T>(ref reader, options)!);
    public override void Write(Utf8JsonWriter writer, TWire value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value.Value, options);
}
