using System.Globalization;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer;

public readonly record struct ExplorerVersionAbsent;

public readonly record struct ExplorerVersionInvalid(string Message);

public readonly union ExplorerVersionInput(DateTimeOffset, ExplorerVersionAbsent, ExplorerVersionInvalid);

public static class ExplorerVersion
{
    public const string FieldName = "expectedUpdatedAt";

    public static string FieldId(string collection, string documentId) => $"docver-{collection}-{documentId}";

    public static string Format(DateTimeOffset updatedAt) => updatedAt.ToString("O", CultureInfo.InvariantCulture);

    public static ExplorerVersionInput Parse(string raw) =>
        raw.Length == 0
            ? new ExplorerVersionAbsent()
            : DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : new ExplorerVersionInvalid("The document version is not a valid ISO-8601 timestamp. Reload the explorer and try again.");

    public static bool IsConflict(ApiFailure failure) =>
        string.Equals(DashboardErrorMapper.Map(failure).Code, ApiErrorCodes.PreconditionFailed, StringComparison.Ordinal);

    public static DashboardError ConflictError(ApiFailure failure, string collection, string documentId) =>
        DashboardErrorMapper.Map(failure) with
        {
            Title = "Document changed elsewhere",
            Message = $"{collection}/{documentId} was changed by another client after you opened it, so your save was not applied. The row now shows the latest version and your edits are still in the editor. Review them and save again to overwrite.",
            StatusCode = StatusCodes.Status409Conflict,
            Tone = DashboardTones.Warn,
        };

    public static ValueTask PatchAsync(DatastarWriter writer, string collection, StoredDocument document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(document);
        return writer.PatchComponentAsync<ExplorerVersionField>(
            DashboardResponses.Parameters(
                (nameof(ExplorerVersionField.Collection), collection),
                (nameof(ExplorerVersionField.DocumentId), document.Id),
                (nameof(ExplorerVersionField.UpdatedAt), document.UpdatedAt)),
            $"#{FieldId(collection, document.Id)}",
            DatastarPatchMode.Replace,
            cancellationToken);
    }
}
