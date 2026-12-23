namespace TerraScale.Docs.Pages.ViewModels;

internal static class ExpressionSnippets
{
    public const string FieldAgainstField = """
        {
          "where": { "op": "Gt", "args": [{ "field": "qty" }, { "field": "cap" }] }
        }
        """;

    public const string ComputedSelect = """
        {
          "select": ["sku", { "as": "revenue", "expr": { "op": "Mul", "args": [{ "field": "qty" }, { "field": "price" }] } }],
          "sort": [
            { "expr": { "op": "Mul", "args": [{ "field": "qty" }, { "field": "price" }] }, "direction": "Desc" },
            { "field": "id" }
          ],
          "limit": 50
        }
        """;

    public const string NullOrMissing = """
        {
          "where": {
            "op": "Eq",
            "args": [{ "op": "TypeOf", "args": [{ "field": "meta.note" }] }, { "value": "null" }]
          }
        }
        """;

    public const string MonthlyAggregate = """
        {
          "groupBy": [
            { "as": "month", "expr": { "op": "DateTrunc", "args": [{ "field": "sold_at" }, { "value": "month" }, { "value": "America/Sao_Paulo" }] } }
          ],
          "metrics": [
            { "as": "revenue", "function": "Sum", "expr": { "op": "Mul", "args": [{ "field": "qty" }, { "field": "price" }] } },
            { "as": "orders", "function": "Count" }
          ],
          "having": { "op": "Gt", "field": "orders", "value": 1 },
          "sort": [{ "field": "revenue", "direction": "Desc" }],
          "limit": 12
        }
        """;

    public const string MonthlyAnswer = """
        {
          "rows": [
            { "month": "2026-03-01T03:00:00.0000000Z", "revenue": 66.5, "orders": 4 },
            { "month": "2026-01-01T03:00:00.0000000Z", "revenue": 61.5, "orders": 3 }
          ],
          "nextCursor": "eyJr..."
        }
        """;
}
