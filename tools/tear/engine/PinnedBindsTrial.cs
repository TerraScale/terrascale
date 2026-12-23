using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

public sealed class PinnedBindsTrial : ITearTest
{
    private const string Notes = "notes";
    private const int ProbedWords = 24;
    private const int WordLength = 16;

    private static readonly string[] Ops =
    [
        "insert", "insert-raw", "upsert", "replace", "patch-body", "patch-body-raw",
        "patch-note-raw", "conditional", "conditional-note", "batch-raw", "transaction", "bulk-note",
    ];

    private readonly DocumentEngine _writer;
    private readonly DocumentEngine _follower;
    private readonly TrialClock _clock;
    private readonly string _rootDirectory;
    private readonly Dictionary<string, Note> _expected = new(StringComparer.Ordinal);
    private long _copiedSeq;
    private int _tag;
    private bool _closed;

    private PinnedBindsTrial(DocumentEngine writer, DocumentEngine follower, TrialClock clock, string rootDirectory)
    {
        _writer = writer;
        _follower = follower;
        _clock = clock;
        _rootDirectory = rootDirectory;
    }

    public string Id => "pinned-binds";

    public int MaxConcurrency => 4;

    private sealed record Note(string Body, string Text, int Score);

    private sealed record Written(string Id, Note? Note);

    public static async Task<PinnedBindsTrial> OpenAsync(TearRequest request)
    {
        var root = Path.Combine(request.DataDir, "pinned-binds");
        var writerDirectory = Path.Combine(root, "writer");
        var followerDirectory = Path.Combine(root, "follower");
        await EngineHelpers.PrepareDirectoryAsync(writerDirectory).ConfigureAwait(false);
        await EngineHelpers.PrepareDirectoryAsync(followerDirectory).ConfigureAwait(false);
        var clock = new TrialClock(request.NowNs);
        var trial = new PinnedBindsTrial(
            new DocumentEngine(writerDirectory, clock.Provider, "pin-writer", 4),
            new DocumentEngine(followerDirectory, clock.Provider, "pin-follower", 4),
            clock,
            root);
        try
        {
            var definition = new CreateCollectionRequest(
                Notes,
                CollectionMode.Schema,
                [
                    new FieldDefinition("body", FieldType.Text, Required: true, Searchable: true),
                    new FieldDefinition("note", FieldType.Text),
                    new FieldDefinition("score", FieldType.Whole, Required: true),
                ],
                [],
                []);
            _ = EngineHelpers.RequireCreated(await trial._writer.CreateCollectionAsync(EngineHelpers.DatabaseKey, definition).ConfigureAwait(false));
            await trial.CopyToFollowerAsync().ConfigureAwait(false);
            await SlowSteps.AddAsync(writerDirectory, Notes).ConfigureAwait(false);
            await SlowSteps.AddAsync(followerDirectory, Notes).ConfigureAwait(false);
        }
        catch
        {
            await trial.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return trial;
    }

    public void SyncClock(ulong nowNs) => _clock.Sync(nowNs);

    public Task<JsonElement> ChoicesAsync()
    {
        var choices = new JsonArray();
        foreach (var op in Ops)
        {
            var tag = ++_tag;
            choices.Add(new JsonObject
            {
                ["weight"] = 1,
                ["action"] = new JsonObject
                {
                    ["op"] = op,
                    ["tag"] = tag,
                    ["words"] = 800 + (tag * 397 % 1600),
                },
            });
        }

        return Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["choices"] = choices }));
    }

    public async Task<JsonElement> ActAsync(JsonElement action)
    {
        var results = await ActRoundAsync([action]).ConfigureAwait(false);
        return results[0];
    }

    public async Task<JsonElement[]> ActRoundAsync(IReadOnlyList<JsonElement> actions)
    {
        _clock.Advance(1);
        Written[][] rounds;
        using (new MemoryMover())
        {
            var writes = new Task<Written[]>[actions.Count];
            for (var lane = 0; lane < actions.Count; lane++)
            {
                var place = lane;
                writes[lane] = Task.Run(() => WriteAsync(place, actions[place]));
            }

            rounds = await Task.WhenAll(writes).ConfigureAwait(false);
            await CopyToFollowerAsync().ConfigureAwait(false);
        }

        var results = new JsonElement[actions.Count];
        for (var lane = 0; lane < rounds.Length; lane++)
        {
            foreach (var written in rounds[lane])
            {
                if (written.Note is { } note)
                {
                    _expected[written.Id] = note;
                }

                await VerifyAsync(written.Id).ConfigureAwait(false);
            }

            results[lane] = EngineHelpers.ToElement(new JsonObject
            {
                ["op"] = ReadText(actions[lane], "op"),
                ["documents"] = rounds[lane].Length,
            });
        }

        await RemoveBatchDocumentsAsync(rounds).ConfigureAwait(false);
        return results;
    }

    public Task<JsonElement> SettleAsync() =>
        Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["documents"] = _expected.Count }));

    public async Task CheckAsync()
    {
        foreach (var id in _expected.Keys)
        {
            await VerifyAsync(id).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        await _writer.DisposeAsync().ConfigureAwait(false);
        await _follower.DisposeAsync().ConfigureAwait(false);
        await EngineHelpers.DeleteDirectoryAsync(_rootDirectory).ConfigureAwait(false);
    }

    private async Task<Written[]> WriteAsync(int lane, JsonElement action)
    {
        var id = $"lane{lane}";
        var op = ReadText(action, "op");
        var tag = (action.GetProperty("tag").GetInt32() * MaxConcurrency) + lane;
        var words = action.GetProperty("words").GetInt32();
        if (op == "batch-raw")
        {
            return await InsertBatchAsync(tag, words).ConfigureAwait(false);
        }

        var known = _expected.GetValueOrDefault(id);
        if (known is null && op is not ("insert" or "insert-raw" or "upsert"))
        {
            known = MakeNote(tag, "s", words);
            var seeded = await _writer.InsertDocumentUtf8Async(EngineHelpers.DatabaseKey, Notes, Payload(known), id).ConfigureAwait(false);
            _ = EngineHelpers.RequireStored(seeded, "seed " + id);
        }

        var next = MakeNote(tag, "n", words);
        MemoryMover.DropPooledArrays();
        switch (op)
        {
            case "insert":
                await RemoveAsync(id, known).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(await _writer.InsertDocumentAsync(EngineHelpers.DatabaseKey, Notes, Element(next), id).ConfigureAwait(false), op);
                return [new Written(id, next)];
            case "insert-raw":
                await RemoveAsync(id, known).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(await _writer.InsertDocumentUtf8Async(EngineHelpers.DatabaseKey, Notes, Payload(next), id).ConfigureAwait(false), op);
                return [new Written(id, next)];
            case "upsert":
                _ = EngineHelpers.RequireStored(await _writer.UpsertDocumentAsync(EngineHelpers.DatabaseKey, Notes, id, Element(next)).ConfigureAwait(false), op);
                return [new Written(id, next)];
            case "replace":
                _ = EngineHelpers.RequireStored(await _writer.UpdateDocumentUtf8Async(EngineHelpers.DatabaseKey, Notes, id, Payload(next), partial: false).ConfigureAwait(false), op);
                return [new Written(id, next)];
            case "patch-body":
                _ = EngineHelpers.RequireStored(await _writer.UpdateDocumentAsync(EngineHelpers.DatabaseKey, Notes, id, Element(Fields("body", next.Body)), partial: true).ConfigureAwait(false), op);
                return [new Written(id, known! with { Body = next.Body })];
            case "patch-body-raw":
                _ = EngineHelpers.RequireStored(await _writer.UpdateDocumentUtf8Async(EngineHelpers.DatabaseKey, Notes, id, Fields("body", next.Body)).ConfigureAwait(false), op);
                return [new Written(id, known! with { Body = next.Body })];
            case "patch-note-raw":
                _ = EngineHelpers.RequireStored(await _writer.UpdateDocumentUtf8Async(EngineHelpers.DatabaseKey, Notes, id, Fields("note", next.Text)).ConfigureAwait(false), op);
                return [new Written(id, known! with { Text = next.Text })];
            case "conditional":
                await UpdateConditionallyAsync(id, Payload(next)).ConfigureAwait(false);
                return [new Written(id, next)];
            case "conditional-note":
                await UpdateConditionallyAsync(id, Fields("note", next.Text)).ConfigureAwait(false);
                return [new Written(id, known! with { Text = next.Text })];
            case "transaction":
                await UpsertInTransactionAsync(id, next).ConfigureAwait(false);
                return [new Written(id, next)];
            case "bulk-note":
                await UpdateManyAsync(known!.Score, next.Text).ConfigureAwait(false);
                return [new Written(id, known with { Text = next.Text })];
            default:
                throw new ProtocolErrorException("unknown action: " + op, null);
        }
    }

    private async Task RemoveAsync(string id, Note? known)
    {
        if (known is not null)
        {
            _ = EngineHelpers.RequireDeleted(await _writer.DeleteDocumentAsync(EngineHelpers.DatabaseKey, Notes, id).ConfigureAwait(false), "remove " + id);
        }
    }

    private async Task<Written[]> InsertBatchAsync(int tag, int words)
    {
        var notes = new Note[2];
        var payloads = new ReadOnlyMemory<byte>[notes.Length];
        for (var i = 0; i < notes.Length; i++)
        {
            notes[i] = MakeNote(tag, "b" + i.ToString(CultureInfo.InvariantCulture), words);
            payloads[i] = Payload(notes[i]);
        }

        MemoryMover.DropPooledArrays();
        var response = RequireCommitted(await _writer.InsertBatchUtf8Async(EngineHelpers.DatabaseKey, Notes, payloads).ConfigureAwait(false));
        return [.. response.Results.Select((item, i) => new Written(item.Id, notes[i]))];
    }

    private async Task UpsertInTransactionAsync(string id, Note next)
    {
        var request = new TransactionRequest([new TransactionOperation(TransactionOpKind.Upsert, Notes, id, Element(next))]);
        _ = RequireCommitted(await _writer.ExecuteTransactionAsync(EngineHelpers.DatabaseKey, request).ConfigureAwait(false));
    }

    private async Task UpdateConditionallyAsync(string id, byte[] changes)
    {
        var current = await ReadAsync(_writer, id).ConfigureAwait(false);
        var outcome = await _writer.UpdateDocumentConditionalAsync(
            EngineHelpers.DatabaseKey, Notes, id, Element(changes), partial: true,
            current.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        _ = outcome switch
        {
            StoredDocument stored => stored,
            CollectionNotFound or DocumentNotFound or PreconditionFailed or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure =>
                throw new AssertFailureException("pinned-write", $"conditional update of {id} was refused: {outcome.Value}"),
            StorageFailure failure => throw new DefectException("conditional update: " + failure.Detail),
        };
    }

    private async Task UpdateManyAsync(int score, string text)
    {
        var request = new BulkUpdateRequest(new FilterNode(FilterOperator.Eq, "score", EngineHelpers.ToElement(JsonValue.Create(score))), Element(Fields("note", text)));
        var outcome = await _writer.UpdateManyAsync(EngineHelpers.DatabaseKey, Notes, request).ConfigureAwait(false);
        var affected = outcome switch
        {
            BulkWriteResponse response => response.Affected,
            BulkWriteLimitExceeded or CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure =>
                throw new AssertFailureException("pinned-write", $"bulk update was refused: {outcome.Value}"),
            StorageFailure failure => throw new DefectException("bulk update: " + failure.Detail),
        };
        if (affected != 1)
        {
            throw new AssertFailureException("pinned-write", $"bulk update changed {affected} documents with score {score}");
        }
    }

    private async Task CopyToFollowerAsync()
    {
        while (true)
        {
            var batch = RequirePulled(await _writer.PullLocalOpLogBatchAsync(EngineHelpers.DatabaseKey, _copiedSeq, 50, 10_000_000).ConfigureAwait(false));
            if (batch.Entries.Count == 0)
            {
                return;
            }

            MemoryMover.DropPooledArrays();
            var result = RequireApplied(await _follower.ApplyRemoteBatchAsync(EngineHelpers.DatabaseKey, batch.Entries, batch.RestoreEpoch).ConfigureAwait(false));
            if (result.AppliedCount != batch.Entries.Count)
            {
                throw new AssertFailureException("pinned-copy", $"the follower applied {result.AppliedCount} of {batch.Entries.Count} entries: {result}");
            }

            _copiedSeq = batch.Entries[^1].Seq;
        }
    }

    private async Task RemoveBatchDocumentsAsync(Written[][] rounds)
    {
        foreach (var written in rounds.SelectMany(static round => round).Where(static written => !written.Id.StartsWith("lane", StringComparison.Ordinal)))
        {
            await RemoveAsync(written.Id, written.Note).ConfigureAwait(false);
            _ = _expected.Remove(written.Id);
        }
    }

    private async Task VerifyAsync(string id)
    {
        var note = _expected[id];
        foreach (var engine in new[] { _writer, _follower })
        {
            var stored = await ReadAsync(engine, id).ConfigureAwait(false);
            RequireSame(engine, id, "body", note.Body, stored.Data["body"].GetString());
            RequireSame(engine, id, "note", note.Text, stored.Data["note"].GetString());
            if (stored.Data["score"].GetInt32() != note.Score)
            {
                throw new AssertFailureException("pinned-document", $"{engine.NodeId} stored another score for {id}");
            }

            var hits = RequireFound(await engine.SearchAsync(EngineHelpers.DatabaseKey, Notes, new SearchRequest(ProbeWords(note.Body))).ConfigureAwait(false));
            if (hits.Count != 1 || hits[0].Id != id)
            {
                throw new AssertFailureException("pinned-search", $"{engine.NodeId} finds {hits.Count} documents for the words of {id}");
            }
        }
    }

    private static void RequireSame(DocumentEngine engine, string id, string field, string expected, string? observed)
    {
        if (string.Equals(expected, observed, StringComparison.Ordinal))
        {
            return;
        }

        var at = expected.AsSpan().CommonPrefixLength(observed);
        throw new AssertFailureException(
            "pinned-document",
            $"{engine.NodeId} stored a damaged {field} for {id} at character {at} of {expected.Length}",
            expected.Substring(at, Math.Min(40, expected.Length - at)),
            observed?.Substring(at, Math.Min(40, observed.Length - at)));
    }

    private static async Task<StoredDocument> ReadAsync(DocumentEngine engine, string id)
    {
        var outcome = await engine.GetDocumentAsync(EngineHelpers.DatabaseKey, Notes, id).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument stored => stored,
            CollectionNotFound or DocumentNotFound or EngineValidationFailure =>
                throw new AssertFailureException("pinned-document", $"{engine.NodeId} has no {id}: {outcome.Value}"),
            StorageFailure failure => throw new DefectException("read document: " + failure.Detail),
        };
    }

    private static OpLogBatch RequirePulled(LocalOpLogBatchOutcome outcome) => outcome switch
    {
        OpLogBatch batch => batch,
        DatabaseNotLocal => throw new AssertFailureException("pinned-copy", "the writer lost its database"),
        StorageFailure failure => throw new DefectException("read log: " + failure.Detail),
    };

    private static ApplyRemoteBatchResult RequireApplied(ApplyRemoteBatchOutcome outcome) => outcome switch
    {
        ApplyRemoteBatchResult result => result,
        ApplyRemoteBatchPartial partial => throw new DefectException("apply log: " + partial.Failure.Detail),
        StorageFailure failure => throw new DefectException("apply log: " + failure.Detail),
    };

    private static IReadOnlyList<StoredDocument> RequireFound(QueryDocumentsOutcome outcome) => outcome switch
    {
        QueryResponse response => response.Items,
        CollectionNotFound or EngineValidationFailure => throw new AssertFailureException("pinned-search", $"search was refused: {outcome.Value}"),
        StorageFailure failure => throw new DefectException("search: " + failure.Detail),
    };

    private static TransactionResponse RequireCommitted(TransactionOutcome outcome) => outcome switch
    {
        TransactionResponse response => response,
        CollectionNotFound or DocumentNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure =>
            throw new AssertFailureException("pinned-write", $"transaction was refused: {outcome.Value}"),
        StorageFailure failure => throw new DefectException("transaction: " + failure.Detail),
    };

    private static Note MakeNote(int tag, string part, int words) =>
        new(MakeText($"b{tag:x}{part}", words), MakeText($"t{tag:x}{part}", words), tag);

    private static string MakeText(string prefix, int words)
    {
        var text = new StringBuilder(words * WordLength);
        for (var i = 0; i < words; i++)
        {
            var start = text.Length;
            text.Append(prefix).Append('q').Append(i.ToString("x", CultureInfo.InvariantCulture)).Append('z');
            text.Append('e', WordLength - 1 - (text.Length - start)).Append(' ');
        }

        return text.ToString(0, text.Length - 1);
    }

    private static string ProbeWords(string body)
    {
        var words = (body.Length + 1) / WordLength;
        return string.Join(' ', Enumerable.Range(0, ProbedWords).Select(i => body.Substring(i * (words - 1) / (ProbedWords - 1) * WordLength, WordLength - 1)));
    }

    private static byte[] Payload(Note note) =>
        Encoding.UTF8.GetBytes($$"""{"body":"{{note.Body}}","note":"{{note.Text}}","score":{{note.Score}}}""");

    private static byte[] Fields(string name, string value) =>
        Encoding.UTF8.GetBytes($$"""{"{{name}}":"{{value}}"}""");

    private static JsonElement Element(Note note) => Element(Payload(note));

    private static JsonElement Element(byte[] payload) => JsonElement.Parse(payload);

    private static string ReadText(JsonElement action, string field) =>
        action.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
}
