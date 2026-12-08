using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private readonly union LegacyDocumentOutcome(StoredDocument, FileCatalogNotFound, FileCatalogStorageError);

    private readonly union CatalogFlagOutcome(bool, FileCatalogStorageError);

    private readonly union CatalogCountOutcome(int, FileCatalogStorageError);

    private readonly union CatalogIdOutcome(string, FileCatalogStorageError);

    private readonly union LegacyDocumentsOutcome(List<StoredDocument>, FileCatalogStorageError);

    private readonly union LegacyPageOutcome(IReadOnlyList<StoredDocument>, FileCatalogNotFound, FileCatalogStorageError);

    private readonly union LegacyOriginRowsOutcome(List<LegacyOriginRow>, FileCatalogStorageError);

    private readonly union ChangeFeedOutcome(IReadOnlyList<OpLogEntry>, FileCatalogStorageError);

    private readonly union LegacyImportOutcome(LegacyImportResult, FileCatalogStorageError);

    private readonly union LegacyCopyOutcome(ObjectPutResult, StorageError, FileCatalogNotFound, FileCatalogStorageError);

    private readonly union PruneBoundsOutcome(PruneBounds, FileCatalogStorageError);

    private readonly union PurgeBatchStepOutcome(PurgeBatchStep, FileCatalogStorageError);

    private readonly union NamedOpOutcome(NamedOp, RemoteApplyFailed);

    private readonly record struct NamedOp(FileOpLogRecord Op, string? BucketName);

    private readonly record struct PurgeBatchStep(bool More, bool Queued);

    private sealed record PruneBounds(long OpLogBoundary, OpLogAckHolder? Holder, Dictionary<string, (long Hlc, long UpdatedAtMs)> CaughtUp);

    private sealed record ReconcileResult(int Removed, List<FileReconcileHold> Held);

    private readonly record struct BlobUpsert(bool Created, bool Revived);

    private static List<StoredDocument> DocumentsOf(LegacyDocumentsOutcome read) =>
        read switch
        {
            List<StoredDocument> documents => documents,
            FileCatalogStorageError => [],
        };

    private static bool TryParseJson(string? json, [NotNullWhen(true)] out JsonDocument? document, out string error)
    {
        try
        {
            document = JsonDocument.Parse(json ?? string.Empty);
            error = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            document = null;
            error = ex.Message;
            return false;
        }
    }
}
