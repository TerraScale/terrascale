using TerraScale.Engine.Query;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static string? ValidateSelect(IReadOnlyList<string>? select) =>
        SelectEntries.HasComputed(select)
            ? "Computed select entries ({\"as\",\"expr\"}) are available in query only."
            : ValidatePlainSelect(select);

    private static string? ValidatePlainSelect(IReadOnlyList<string>? select)
    {
        if (select is null) { return null; }
        if (select.Count > MaxSelectFields) { return $"Select accepts at most {MaxSelectFields} fields."; }
        for (var i = 0; i < select.Count; i++) { if (string.IsNullOrWhiteSpace(select[i])) { return $"Select entry {i} must name a field."; } }
        return null;
    }
}
