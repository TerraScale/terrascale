using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.Dashboard.Pages.Explorer.Models;

public readonly record struct DocumentInputInvalid(string Message);

public readonly union DocumentInput(JsonObject, DocumentInputInvalid);

public sealed record ImportBatch(IReadOnlyList<JsonElement> Documents, string Format);

public readonly union ImportInput(ImportBatch, DocumentInputInvalid);

public sealed record UpdateDocumentInput(string DocumentId, string VersionRaw, string JsonRaw, string Mode);

public readonly record struct ExplorerMutated(string Title, string Message, string? ResetFormId = null);

public readonly record struct ExplorerDocumentSaved(string Title, string Message, string Collection, StoredDocument Document);

public readonly record struct ExplorerVersionConflict(DashboardError Error, string Collection, StoredDocument? Latest);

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
