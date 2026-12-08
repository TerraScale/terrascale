using System.Globalization;

namespace TerraScale.Dashboard.Pages.Explorer.Models;

public readonly record struct ExplorerVersionAbsent;

public readonly record struct ExplorerVersionInvalid(string Message);

public readonly union ExplorerVersionInput(DateTimeOffset, ExplorerVersionAbsent, ExplorerVersionInvalid);

public static class ExplorerVersion
{
    public const string FieldName = "expectedUpdatedAt";

    public const string OriginalFieldName = "original";

    public static string EditorId(string collection, string documentId) => $"doceditor-{collection}-{documentId}";

    public static string Format(DateTimeOffset updatedAt) => updatedAt.ToString("O", CultureInfo.InvariantCulture);

    public static ExplorerVersionInput Parse(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return raw.Length == 0
            ? new ExplorerVersionAbsent()
            : DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : new ExplorerVersionInvalid("The document version is not a valid ISO-8601 timestamp. Reload the explorer and try again.");
    }

    public static bool IsConflict(ApiFailure failure) =>
        string.Equals(DashboardErrorMapper.Map(failure).Code, ApiErrorCodes.PreconditionFailed, StringComparison.Ordinal);

    public static DashboardError ConflictError(ApiFailure failure, string collection, string documentId, ExplorerConflictSummary? summary) =>
        DashboardErrorMapper.Map(failure) with
        {
            Title = "Document changed elsewhere",
            Message = summary is { } changed
                ? $"{collection}/{documentId} was changed by another client after you opened it, so nothing was saved. They changed {Describe(changed.Theirs)}. Your edits were re-applied on top of the latest version{(changed.Both.Count > 0 ? $"; {Describe(changed.Both)} changed on both sides and keeps your value" : string.Empty)}. Review the editor and save again; only the fields you changed are sent."
                : $"{collection}/{documentId} was changed or deleted by another client after you opened it, so nothing was saved. Reload the Explorer to edit the latest version.",
            StatusCode = StatusCodes.Status409Conflict,
            Tone = DashboardTones.Warn,
        };

    public static DashboardError DeleteConflictError(ApiFailure failure, string collection, string documentId) =>
        DashboardErrorMapper.Map(failure) with
        {
            Title = "Document changed elsewhere",
            Message = $"{collection}/{documentId} was changed by another client after this row was loaded, so nothing was deleted. The row now shows the latest version; review it and delete again if it should still go.",
            StatusCode = StatusCodes.Status409Conflict,
            Tone = DashboardTones.Warn,
        };

    private static string Describe(IReadOnlyList<string> paths) => paths.Count switch
    {
        0 => "nothing you can see in the editor",
        <= 5 => string.Join(", ", paths),
        _ => $"{string.Join(", ", paths.Take(5))} and {paths.Count - 5} more fields",
    };
}
