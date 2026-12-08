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
        var fetched = await FetchQueryRowsAsync(scope, plan, request with { IncludeTotal = false }, catalog.Schemas, cancellationToken).ConfigureAwait(false);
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
                writer.WriteStartArray();
                for (var i = 0; i < items.Count; i++)
                {
                    WriteExportStoredDocument(writer, items[i]);
                    if (writer.BytesPending >= ExportFlushThresholdBytes)
                    {
                        writer.Flush();
                        var flushed = await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                        if (flushed.IsCanceled || flushed.IsCompleted)
                        {
                            return new ExportCompleted(i + 1);
                        }
                    }
                }
                writer.WriteEndArray();
                writer.Flush();
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                long pendingBytes = 0;
                for (var i = 0; i < items.Count; i++)
                {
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
                        var flushed = await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                        if (flushed.IsCanceled || flushed.IsCompleted)
                        {
                            return new ExportCompleted(i + 1);
                        }
                    }
                }
                if (pendingBytes > 0)
                {
                    await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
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
        writer.WriteString("createdAt"u8, doc.CreatedAt);
        writer.WriteString("updatedAt"u8, doc.UpdatedAt);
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
