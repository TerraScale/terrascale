using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Dashboard.Pages.Explorer.Models;

public readonly record struct DocumentInputInvalid(string Message);

public readonly union DocumentInput(JsonObject, DocumentInputInvalid);

public sealed record ImportBatch(IReadOnlyList<JsonElement> Documents, string Format);

public readonly union ImportInput(ImportBatch, DocumentInputInvalid);

public sealed record UpdateDocumentInput(string DocumentId, string VersionRaw, string OriginalRaw, string JsonRaw, string Mode);

public sealed record ExplorerPatch(JsonObject Set, IReadOnlyList<string> Unset)
{
    public bool IsEmpty => Set.Count == 0 && Unset.Count == 0;
}

public sealed record ExplorerConflictSummary(IReadOnlyList<string> Theirs, IReadOnlyList<string> Yours, IReadOnlyList<string> Both);

public sealed record ExplorerRebased(JsonObject Editor, ExplorerConflictSummary Summary);

public sealed record ExplorerEditorState(StoredDocument Document, string? EditorJson, ExplorerConflictSummary? Conflict);

public readonly record struct ExplorerMutated(string Title, string Message, string? ResetFormId = null);

public readonly record struct ExplorerDocumentSaved(string Title, string Message, string Collection, ExplorerEditorState Editor);

public readonly record struct ExplorerVersionConflict(DashboardError Error, string Collection, ExplorerEditorState? Editor);

public readonly record struct ExplorerValidationFailed(string Message);

public readonly record struct ExplorerApiFailed(ApiFailure Failure);

public readonly union ExplorerCommandOutcome(
    ExplorerMutated,
    ExplorerDocumentSaved,
    ExplorerVersionConflict,
    ExplorerValidationFailed,
    ExplorerApiFailed);

public readonly record struct ExplorerExportReady(DownloadedExport Download);

public readonly record struct ExplorerExportInvalid(string Message);

public readonly record struct ExplorerExportFailed(DashboardError Error);

public readonly union ExplorerExportOutcome(ExplorerExportReady, ExplorerExportInvalid, ExplorerExportFailed);
