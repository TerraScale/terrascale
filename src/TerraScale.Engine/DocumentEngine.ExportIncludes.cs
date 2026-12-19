using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private static async ValueTask<ExportStreamOutcome> ExportWithIncludesAsync(
        SqliteConnection conn,
        CompiledSchemaCatalog catalog,
        QueryPlan plan,
        QueryRequest request,
        bool ndjson,
        PipeWriter destination,
        CancellationToken cancellationToken)
    {
        var scope = new ReadScope(conn, null, cancellationToken);
        var fetched = await FetchQueryRowsAsync(scope, plan, request with { IncludeTotal = false }, catalog.Schemas, catalog, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            CollectionNotFound nf => nf,
            EngineValidationFailure v => v,
            StorageFailure s => s,
            QueryResponse page => await WriteMaterializedExportAsync(page.Items, ndjson, destination, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<ExportStreamOutcome> WriteMaterializedExportAsync(
        IReadOnlyList<StoredDocument> items,
        bool ndjson,
        PipeWriter destination,
        CancellationToken cancellationToken)
    {
        var writer = new Utf8JsonWriter(destination, EngineJson.FastWriterOptions);
        try
        {
            if (!ndjson)
            {
                long bytesAtLastFlush = 0;
                writer.WriteStartArray();
                for (var i = 0; i < items.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WriteExportStoredDocument(writer, items[i]);
                    if (writer.BytesCommitted + writer.BytesPending - bytesAtLastFlush >= ExportFlushThresholdBytes)
                    {
                        writer.Flush();
                        bytesAtLastFlush = writer.BytesCommitted;
                        if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } interrupted)
                        {
                            return interrupted;
                        }
                    }
                }
                writer.WriteEndArray();
                writer.Flush();
                if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } finalFailure)
                {
                    return finalFailure;
                }
            }
            else
            {
                long pendingBytes = 0;
                for (var i = 0; i < items.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WriteExportStoredDocument(writer, items[i]);
                    writer.Flush();
                    pendingBytes += writer.BytesCommitted + 1;
                    var nl = destination.GetSpan(1);
                    nl[0] = (byte)'\n';
                    destination.Advance(1);
                    writer.Reset(destination);
                    if (pendingBytes >= ExportFlushThresholdBytes)
                    {
                        pendingBytes = 0;
                        if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } interrupted)
                        {
                            return interrupted;
                        }
                    }
                }
                if (pendingBytes > 0)
                {
                    if (await FlushExportAsync(destination, cancellationToken).ConfigureAwait(false) is { } interrupted)
                    {
                        return interrupted;
                    }
                }
            }

            return new ExportCompleted(items.Count);
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static void WriteExportStoredDocument(Utf8JsonWriter writer, StoredDocument doc)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, doc.Id);
        writer.WriteString("createdAt"u8, doc.CreatedAt.ToUniversalTime());
        writer.WriteString("updatedAt"u8, doc.UpdatedAt.ToUniversalTime());
        writer.WritePropertyName("data"u8);
        writer.WriteStartObject();
        foreach (var kvp in doc.Data)
        {
            writer.WritePropertyName(kvp.Key);
            kvp.Value.WriteTo(writer);
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
