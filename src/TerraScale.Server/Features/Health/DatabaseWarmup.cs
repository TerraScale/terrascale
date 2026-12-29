using System.Buffers;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Health;

public readonly record struct DatabaseWarmed;

public readonly record struct DatabaseWarmupFailed(string Reason);

public readonly union DatabaseWarmupOutcome(DatabaseWarmed, DatabaseWarmupFailed);

public static class DatabaseWarmup
{
    private const string Database = "warmup";

    private const string Collection = "items";

    private const int Passes = 2;

    public static async Task<DatabaseWarmupOutcome> RunAsync(TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        DirectoryInfo? folder = null;
        try
        {
            folder = Directory.CreateTempSubdirectory("ts-warmup-");
            await using var engine = new DocumentEngine(folder.FullName, timeProvider, Database, 1);
            var created = await engine.CreateCollectionAsync(
                Database,
                new CreateCollectionRequest(
                    Collection,
                    CollectionMode.Hybrid,
                    [new FieldDefinition("rev", FieldType.Whole), new FieldDefinition("title", FieldType.Text) { Searchable = true }]),
                cancellationToken);
            if (created is not CollectionDefinition)
            {
                return new DatabaseWarmupFailed("The warm-up collection could not be created.");
            }

            for (var pass = 0; pass < Passes; pass++)
            {
                await ExerciseAsync(engine, cancellationToken);
            }

            return new DatabaseWarmed();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new DatabaseWarmupFailed(ex.Message);
        }
        finally
        {
            Delete(folder);
        }
    }

    private static async Task ExerciseAsync(DocumentEngine engine, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<JsonElement>("""{"rev":1,"title":"warm","extra":{"text":"up"}}""", ServerJson.Options);
        var transaction = JsonSerializer.Deserialize<TransactionRequest>(
            """{"returnDocuments":false,"operations":[{"op":"Create","collection":"items","data":{"rev":1,"title":"a"}},{"op":"Upsert","collection":"items","id":"one","data":{"rev":1,"title":"b"}},{"op":"Delete","collection":"items","id":"none","ifExists":true}]}""",
            ServerJson.Options)!;
        var query = JsonSerializer.Deserialize<QueryRequest>("""{"where":{"rev":{"gte":0}},"sort":[{"field":"rev"}],"limit":10,"includeTotal":false}""", ServerJson.Options)!;
        var output = new ArrayBufferWriter<byte>();

        _ = await engine.ExecuteTransactionAsync(Database, transaction, new TransactionTrace(), cancellationToken);
        if (await engine.UpsertDocumentAsync(Database, Collection, "one", payload, cancellationToken) is StoredDocument written)
        {
            _ = await engine.UpdateDocumentConditionalAsync(Database, Collection, "one", payload, partial: false, written.UpdatedAt.ToString("O"), cancellationToken);
        }

        _ = await engine.UpdateDocumentAsync(Database, Collection, "one", payload, partial: true, cancellationToken);
        _ = await engine.WriteDocumentJsonAsync(Database, Collection, "one", output, cancellationToken: cancellationToken);
        _ = await engine.WriteQueryJsonAsync(Database, Collection, query, output, cancellationToken);
        _ = await engine.WriteQueryJsonAsync(Database, Collection, new QueryRequest { Limit = 10, IncludeTotal = false }, output, cancellationToken);
    }

    private static void Delete(DirectoryInfo? folder)
    {
        try
        {
            folder?.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }
}
