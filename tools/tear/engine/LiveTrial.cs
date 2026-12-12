using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;

namespace TerraScale.TearHost;

public sealed class LiveTrial : ITearTest
{
    private const int WindowSize = 2;
    private static readonly Dictionary<string, LiveQuerySpec> Queries = new(StringComparer.Ordinal)
    {
        ["all"] = new(EngineHelpers.CollectionName, Query: EngineHelpers.ItemsQuery()),
        ["flagged"] = new(EngineHelpers.CollectionName, Query: new QueryRequest(
            Where: new FilterNode(FilterOperator.Eq, "flag", EngineHelpers.ParseElement("true")),
            Sort: [new SortSpec("score", SortDirection.Desc), new SortSpec("title")],
            Limit: WindowSize), IncludeTotal: true),
    };

    private readonly DocumentEngine _engine;
    private readonly TrialClock _clock;
    private readonly string _directory;
    private readonly string _rootDirectory;
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LiveQuerySnapshot> _previous = new(StringComparer.Ordinal);
    private bool _closed;

    private LiveTrial(DocumentEngine engine, TrialClock clock, string directory, string rootDirectory, bool bug)
    {
        _engine = engine;
        _clock = clock;
        _directory = directory;
        _rootDirectory = rootDirectory;
        Bug = bug;
    }

    public string Id => "live-differ";

    public int MaxConcurrency => 8;

    public bool Bug { get; }

    public static async Task<LiveTrial> OpenAsync(TearRequest request)
    {
        var root = Path.Combine(request.DataDir, "live-differ");
        var directory = Path.Combine(root, "engine");
        await EngineHelpers.PrepareDirectoryAsync(directory).ConfigureAwait(false);
        var clock = new TrialClock(request.NowNs);
        var engine = new DocumentEngine(directory, clock.Provider, "live-node", 4);
        var trial = new LiveTrial(engine, clock, directory, root, request.Bug is not null);
        try
        {
            await EngineHelpers.CreateItemsCollectionAsync(engine).ConfigureAwait(false);
            await trial.EvaluateAsync().ConfigureAwait(false);
        }
        catch
        {
            await trial.DisposeCoreAsync().ConfigureAwait(false);
            throw;
        }

        return trial;
    }

    public void SyncClock(ulong nowNs) => _clock.Sync(nowNs);

    public Task<JsonElement> ChoicesAsync()
    {
        var byId = _previous["all"].Rows.ToDictionary(static row => row.Id, StringComparer.Ordinal);
        var choices = new JsonArray();
        foreach (var id in EngineHelpers.Pool)
        {
            var count = Counter(id);
            if (!byId.TryGetValue(id, out var current))
            {
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "create",
                    ["id"] = id,
                    ["doc"] = EngineHelpers.MakeDoc(id, count),
                }, weight: 5));
                continue;
            }

            var score = current.Data["score"].GetInt32();
            choices.Add(Patch(id, "score", score == 0 ? 4 : 0));
            choices.Add(Patch(id, "flag", !IsFlagged(current.Data)));
            choices.Add(Patch(id, "meta", new JsonObject
            {
                ["x"] = count + 1,
                ["details"] = new JsonObject
                {
                    [count % 2 == 0 ? "a.b" : "a/b"] = null,
                    ["values"] = new JsonArray(id, count, null),
                },
            }));

            choices.Add(Choice(new JsonObject
            {
                ["op"] = "conditional",
                ["id"] = id,
                ["version"] = current.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                ["partial"] = count % 2 == 1,
                ["doc"] = EngineHelpers.MakeDoc(id, count + 1),
            }, weight: 2));
            var replace = EngineHelpers.MakeDoc(id, count + 1);
            if (count % 3 == 0)
            {
                replace.Remove("meta");
            }
            else if (count % 3 == 1)
            {
                replace.Remove("flag");
            }

            choices.Add(Choice(new JsonObject
            {
                ["op"] = "replace",
                ["id"] = id,
                ["doc"] = replace,
            }, weight: 2));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "delete",
                ["id"] = id,
            }, weight: 1));
        }

        if (byId.Count >= 3)
        {
            choices.Add(Choice(new JsonObject { ["op"] = "reverse" }, weight: 3));
        }

        choices.Add(Choice(new JsonObject
        {
            ["op"] = "advance",
            ["ms"] = 3,
        }, weight: 1));
        return Task.FromResult(EngineHelpers.ToElement(new JsonObject { ["choices"] = choices }));
    }

    public async Task<JsonElement> ActAsync(JsonElement action)
    {
        var op = ReadString(action, "op");
        var id = action.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString() ?? string.Empty
            : string.Empty;
        switch (op)
        {
            case "create":
            {
                var payload = action.GetProperty("doc");
                var outcome = await _engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, payload, id).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(outcome, "create " + id);
                Bump(id);
                break;
            }

            case "patch":
            case "replace":
                await UpdateAsync(id, action.GetProperty("doc"), op).ConfigureAwait(false);
                break;

            case "delete":
            {
                var outcome = await _engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id).ConfigureAwait(false);
                _ = EngineHelpers.RequireDeleted(outcome, "delete " + id);
                Bump(id);
                break;
            }

            case "conditional":
                await CheckConditionalWriteAsync(id, action).ConfigureAwait(false);
                Bump(id);
                break;

            case "reverse":
            {
                var rows = _previous["all"].Rows;
                for (var i = 0; i < rows.Count; i++)
                {
                    var rowId = rows[i].Id;
                    var patch = EngineHelpers.ToElement(new JsonObject { ["score"] = rows.Count - i });
                    await UpdateAsync(rowId, patch, op).ConfigureAwait(false);
                }

                break;
            }

            case "advance":
            {
                var ms = action.TryGetProperty("ms", out var msElement) && msElement.TryGetInt64(out var value) ? value : 0;
                _clock.Advance(ms);
                break;
            }

            default:
                throw new DefectException("unknown live action op '" + op + "'");
        }

        await EvaluateAsync().ConfigureAwait(false);
        var result = new JsonObject
        {
            ["op"] = op,
            ["id"] = id,
            ["docs"] = _previous["all"].Rows.Count,
        };
        return EngineHelpers.ToElement(result);
    }

    public async Task<JsonElement[]> ActRoundAsync(IReadOnlyList<JsonElement> actions)
    {
        if (actions.Count == 1)
        {
            return [await ActAsync(actions[0]).ConfigureAwait(false)];
        }

        var reverseIds = _previous["all"].Rows.Select(static r => r.Id).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new Task<(string Op, string Id, string? Version, string Outcome)>[actions.Count];
        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            tasks[i] = Task.Run(async () =>
            {
                await start.Task.ConfigureAwait(false);
                return await ExecuteConcurrentActionAsync(action, reverseIds).ConfigureAwait(false);
            });
        }

        start.SetResult();
        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        var conditionalWinners = new Dictionary<(string Id, string Version), int>();
        for (var i = 0; i < outcomes.Length; i++)
        {
            var item = outcomes[i];
            if (item.Op is "create" or "patch" or "replace" or "delete" or "conditional" && item.Id.Length > 0)
            {
                Bump(item.Id);
            }
            else if (item.Op == "reverse")
            {
                foreach (var rowId in reverseIds)
                {
                    Bump(rowId);
                }
            }

            if (item.Op == "conditional" && item.Version is not null && item.Outcome == "stored")
            {
                var key = (item.Id, item.Version);
                conditionalWinners[key] = conditionalWinners.TryGetValue(key, out var count) ? count + 1 : 1;
                if (conditionalWinners[key] > 1)
                {
                    throw new AssertFailureException("live-conditional-double-winner", $"multiple conditional writes won for {item.Id} at {item.Version}");
                }
            }
        }

        await EvaluateAsync().ConfigureAwait(false);
        var docsCount = _previous["all"].Rows.Count;
        var results = new JsonElement[outcomes.Length];
        for (var i = 0; i < outcomes.Length; i++)
        {
            results[i] = EngineHelpers.ToElement(new JsonObject
            {
                ["op"] = outcomes[i].Op,
                ["id"] = outcomes[i].Id,
                ["outcome"] = outcomes[i].Outcome,
                ["docs"] = docsCount,
            });
        }

        return results;
    }

    private async Task<(string Op, string Id, string? Version, string Outcome)> ExecuteConcurrentActionAsync(
        JsonElement action,
        string[] reverseIds)
    {
        var op = ReadString(action, "op");
        var id = action.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString() ?? string.Empty
            : string.Empty;
        switch (op)
        {
            case "create":
            {
                var payload = action.GetProperty("doc");
                var outcome = await _engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, payload, id).ConfigureAwait(false);
                var status = outcome switch
                {
                    StoredDocument => "stored",
                    UniqueConstraintFailure => "conflict",
                    CollectionNotFound missing => throw new AssertFailureException("write-outcome", $"create {id}: collection '{missing.Name}' not found"),
                    DocumentNotFound missing => throw new AssertFailureException("write-outcome", $"create {id}: document '{missing.Id}' not found"),
                    EngineValidationFailure invalid => throw new AssertFailureException("write-outcome", $"create {id}: {invalid.Message}"),
                    ForeignKeyFailure foreign => throw new AssertFailureException("write-outcome", $"create {id}: {foreign.Detail}"),
                    StorageFailure failure => throw new DefectException($"create {id}: storage: {failure.Detail}"),
                    _ => throw new DefectException($"create {id}: unexpected outcome"),
                };
                return (op, id, null, status);
            }

            case "patch":
            case "replace":
            {
                var outcome = await _engine.UpdateDocumentAsync(
                    EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, action.GetProperty("doc"), partial: op != "replace").ConfigureAwait(false);
                var status = outcome switch
                {
                    StoredDocument => "stored",
                    DocumentNotFound => "not-found",
                    CollectionNotFound missing => throw new AssertFailureException("write-outcome", $"{op} {id}: collection '{missing.Name}' not found"),
                    EngineValidationFailure invalid => throw new AssertFailureException("write-outcome", $"{op} {id}: {invalid.Message}"),
                    UniqueConstraintFailure unique => throw new AssertFailureException("write-outcome", $"{op} {id}: {unique.Detail}"),
                    ForeignKeyFailure foreign => throw new AssertFailureException("write-outcome", $"{op} {id}: {foreign.Detail}"),
                    StorageFailure failure => throw new DefectException($"{op} {id}: storage: {failure.Detail}"),
                    _ => throw new DefectException($"{op} {id}: unexpected outcome"),
                };
                return (op, id, null, status);
            }

            case "delete":
            {
                var outcome = await _engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id).ConfigureAwait(false);
                var status = outcome switch
                {
                    DocumentDeleted => "deleted",
                    DocumentNotFound => "not-found",
                    CollectionNotFound missing => throw new AssertFailureException("delete-outcome", $"delete {id}: collection '{missing.Name}' not found"),
                    ForeignKeyFailure foreign => throw new AssertFailureException("delete-outcome", $"delete {id}: {foreign.Detail}"),
                    StorageFailure failure => throw new DefectException($"delete {id}: storage: {failure.Detail}"),
                    _ => throw new DefectException($"delete {id}: unexpected outcome"),
                };
                return (op, id, null, status);
            }

            case "conditional":
            {
                var version = ReadString(action, "version");
                var partial = action.GetProperty("partial").GetBoolean();
                var outcome = await _engine.UpdateDocumentConditionalAsync(
                    EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, action.GetProperty("doc"), partial, version).ConfigureAwait(false);
                var status = outcome switch
                {
                    StoredDocument => "stored",
                    PreconditionFailed => "precondition-failed",
                    DocumentNotFound => "not-found",
                    CollectionNotFound => throw new AssertFailureException("conditional-write", $"missing collection for {id}"),
                    EngineValidationFailure invalid => throw new AssertFailureException("conditional-write", invalid.Message),
                    UniqueConstraintFailure unique => throw new AssertFailureException("conditional-write", unique.Detail),
                    ForeignKeyFailure foreign => throw new AssertFailureException("conditional-write", foreign.Detail),
                    StorageFailure failure => throw new DefectException(failure.Detail),
                    _ => throw new DefectException($"conditional {id}: unexpected outcome"),
                };
                if (outcome is StoredDocument winner)
                {
                    var retry = await _engine.UpdateDocumentConditionalAsync(
                        EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, EngineHelpers.ParseElement("""{"score":99}"""), true, version).ConfigureAwait(false);
                    if (retry is StoredDocument accepted)
                    {
                        throw new AssertFailureException("conditional-retry", $"accepted stale version {version} for {id} after write at {winner.UpdatedAt:O}, retry stored at {accepted.UpdatedAt:O}");
                    }

                    if (retry is StorageFailure retryStorage)
                    {
                        throw new DefectException(retryStorage.Detail);
                    }
                }

                return (op, id, version, status);
            }

            case "reverse":
            {
                for (var i = 0; i < reverseIds.Length; i++)
                {
                    var rowId = reverseIds[i];
                    var patch = EngineHelpers.ToElement(new JsonObject { ["score"] = reverseIds.Length - i });
                    var outcome = await _engine.UpdateDocumentAsync(
                        EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, rowId, patch, partial: true).ConfigureAwait(false);
                    if (outcome is StorageFailure failure)
                    {
                        throw new DefectException($"reverse {rowId}: {failure.Detail}");
                    }

                    if (outcome is CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure)
                    {
                        throw new AssertFailureException("write-outcome", $"reverse {rowId} failed unexpectedly");
                    }
                }

                return (op, string.Empty, null, "stored");
            }

            case "advance":
            {
                var ms = action.TryGetProperty("ms", out var msElement) && msElement.TryGetInt64(out var value) ? value : 0;
                _clock.Advance(ms);
                return (op, string.Empty, null, "advanced");
            }

            default:
                throw new DefectException("unknown live action op '" + op + "'");
        }
    }

    public async Task<JsonElement> SettleAsync()
    {
        await CheckAsync().ConfigureAwait(false);
        var result = EngineHelpers.SnapshotJson(_previous["all"]);
        var window = EngineHelpers.SnapshotJson(_previous["flagged"]);
        window["total"] = _previous["flagged"].Total;
        result["flagged"] = window;
        return EngineHelpers.ToElement(result);
    }

    public Task CheckAsync() => EvaluateAsync(stable: true);

    public async ValueTask DisposeAsync() => await DisposeCoreAsync().ConfigureAwait(false);

    private static bool IsFlagged(IReadOnlyDictionary<string, JsonElement> data) =>
        data.TryGetValue("flag", out var flag) && flag.ValueKind == JsonValueKind.True;

    private async Task EvaluateAsync(bool stable = false)
    {
        var outcome = await _engine.ExecuteLiveBatchAsync(EngineHelpers.DatabaseKey, Queries).ConfigureAwait(false);
        var batch = outcome switch
        {
            LiveBatchResult result => result,
            DatabaseAbsent => throw new DefectException("live batch: database absent"),
            StorageFailure failure => throw new DefectException("live batch: " + failure.Detail),
        };
        var docs = await EngineHelpers.QueryItemsAsync(_engine).ConfigureAwait(false);
        var all = docs.OrderBy(static doc => doc.Data["score"].GetInt32())
            .ThenBy(static doc => doc.Data["title"].GetString(), StringComparer.Ordinal).ToArray();
        var flagged = docs.Where(static doc => IsFlagged(doc.Data))
            .OrderByDescending(static doc => doc.Data["score"].GetInt32())
            .ThenBy(static doc => doc.Data["title"].GetString(), StringComparer.Ordinal).ToArray();

        var window = flagged.Take(WindowSize).Select(LiveCanonical.ToLiveRow).ToArray();
        var top = new LiveQuerySnapshot(LiveCanonical.QueryDigest(flagged.Length, window), window, flagged.Length);
        VerifyQuery(batch, "all", EngineHelpers.FullSnapshot(all), stable);
        VerifyQuery(batch, "flagged", top, stable);
    }

    private void VerifyQuery(LiveBatchResult batch, string key, LiveQuerySnapshot full, bool stable)
    {
        if (!batch.Results.TryGetValue(key, out var item))
        {
            throw new AssertFailureException("live-batch", $"missing query {key}");
        }

        var live = item switch
        {
            LiveQuerySnapshot snapshot => snapshot,
            LiveQueryError error => throw new AssertFailureException("live-batch", $"{key}: {error.Code}: {error.Message}"),
        };
        AssertEqual(full, live, "live-equals-full-" + key);

        _previous.TryGetValue(key, out var before);
        if (stable && before is not null)
        {
            AssertEqual(before, live, "live-stable-" + key);
        }

        var delta = LiveOrderDiffer.ComputeDelta(before, live);
        if (Bug && delta is { Changed.Count: > 0 })
        {
            var first = delta.Changed[0];
            delta = delta with { Changed = [first with { Ops = first.Ops.Skip(1).ToArray() }, .. delta.Changed.Skip(1)] };
        }

        var applied = ApplyDelta(before, delta, resume: false);
        AssertEqual(full, applied, "apply-diff-equals-live-" + key);
        if (before is not null)
        {
            var known = before.Rows.ToDictionary(static row => row.Id, static row => row.Hash, StringComparer.Ordinal);
            var resume = LiveOrderDiffer.ComputeDelta(null, live, new LiveResumeState(before.Digest, known));
            AssertEqual(full, ApplyDelta(before, resume, resume: true), "resume-equals-live-" + key);
        }

        _previous[key] = applied;
    }

    private static void AssertEqual(LiveQuerySnapshot expected, LiveQuerySnapshot observed, string name)
    {
        if (observed.Total != expected.Total || observed.AggregateRows is not null)
        {
            throw new AssertFailureException(name, $"expected row total {expected.Total}, observed {observed.Total}, aggregate={observed.AggregateRows is not null}");
        }

        EngineHelpers.AssertSnapshotsEqual(expected, observed, name);
    }

    private async Task UpdateAsync(string id, JsonElement payload, string op)
    {
        var outcome = await _engine.UpdateDocumentAsync(
            EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, payload, partial: op != "replace").ConfigureAwait(false);
        _ = EngineHelpers.RequireStored(outcome, op + " " + id);
        Bump(id);
    }

    private async Task CheckConditionalWriteAsync(string id, JsonElement action)
    {
        var version = ReadString(action, "version");
        var partial = action.GetProperty("partial").GetBoolean();
        var first = await _engine.UpdateDocumentConditionalAsync(
            EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, action.GetProperty("doc"), partial, version).ConfigureAwait(false);
        var winner = first switch
        {
            StoredDocument doc => doc,
            CollectionNotFound or DocumentNotFound => throw new AssertFailureException("conditional-write", $"missing {id}"),
            PreconditionFailed conflict => throw new AssertFailureException("conditional-write", $"rejected {id} at {version}, current {conflict.CurrentUpdatedAt:O}"),
            EngineValidationFailure invalid => throw new AssertFailureException("conditional-write", invalid.Message),
            UniqueConstraintFailure unique => throw new AssertFailureException("conditional-write", unique.Detail),
            ForeignKeyFailure foreign => throw new AssertFailureException("conditional-write", foreign.Detail),
            StorageFailure failure => throw new DefectException(failure.Detail),
        };

        var retry = await _engine.UpdateDocumentConditionalAsync(
            EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, EngineHelpers.ParseElement("""{"score":99}"""), true, version).ConfigureAwait(false);
        var stale = retry switch
        {
            PreconditionFailed conflict => conflict,
            StoredDocument accepted => throw new AssertFailureException("conditional-retry", $"accepted stale version {version} for {id} after write at {winner.UpdatedAt:O}, retry stored at {accepted.UpdatedAt:O}"),
            CollectionNotFound or DocumentNotFound => throw new AssertFailureException("conditional-retry", $"missing {id}"),
            EngineValidationFailure invalid => throw new AssertFailureException("conditional-retry", invalid.Message),
            UniqueConstraintFailure unique => throw new AssertFailureException("conditional-retry", unique.Detail),
            ForeignKeyFailure foreign => throw new AssertFailureException("conditional-retry", foreign.Detail),
            StorageFailure failure => throw new DefectException(failure.Detail),
        };
        if (stale.CurrentUpdatedAt != winner.UpdatedAt)
        {
            throw new AssertFailureException("conditional-retry", $"expected current version {winner.UpdatedAt:O} for {id}, observed {stale.CurrentUpdatedAt:O}");
        }

        var deletion = await _engine.DeleteDocumentConditionalAsync(
            EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, version).ConfigureAwait(false);
        var rejected = deletion switch
        {
            PreconditionFailed conflict => conflict,
            DocumentDeleted => throw new AssertFailureException("conditional-delete", $"deleted {id} at stale version {version} after write at {winner.UpdatedAt:O}"),
            CollectionNotFound or DocumentNotFound => throw new AssertFailureException("conditional-delete", $"missing {id}"),
            EngineValidationFailure invalid => throw new AssertFailureException("conditional-delete", invalid.Message),
            ForeignKeyFailure foreign => throw new AssertFailureException("conditional-delete", foreign.Detail),
            StorageFailure failure => throw new DefectException(failure.Detail),
        };
        if (rejected.CurrentUpdatedAt != winner.UpdatedAt)
        {
            throw new AssertFailureException("conditional-delete", $"expected current version {winner.UpdatedAt:O} for {id}, observed {rejected.CurrentUpdatedAt:O}");
        }
    }

    private async Task DisposeCoreAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        await _engine.DisposeAsync().ConfigureAwait(false);
        await EngineHelpers.DeleteDirectoryAsync(_directory).ConfigureAwait(false);
        await EngineHelpers.DeleteDirectoryAsync(_rootDirectory).ConfigureAwait(false);
    }

    private int Counter(string id) => _counters.TryGetValue(id, out var count) ? count : 0;

    private void Bump(string id) => _counters[id] = Counter(id) + 1;

    private static string ReadString(JsonElement action, string field) =>
        action.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static JsonObject Patch(string id, string field, JsonNode value) =>
        Choice(new JsonObject
        {
            ["op"] = "patch",
            ["id"] = id,
            ["doc"] = new JsonObject { [field] = value },
        }, weight: 2);

    private static JsonObject Choice(JsonObject action, int weight) =>
        new()
        {
            ["weight"] = weight,
            ["action"] = action,
        };

    private static LiveQuerySnapshot ApplyDelta(LiveQuerySnapshot? previous, LiveQueryDelta? delta, bool resume)
    {
        if (delta is null)
        {
            return previous ?? throw new AssertFailureException("live-reset", "missing initial snapshot");
        }

        if (delta.Digest == previous?.Digest || delta.AggregateRows is not null
            || delta.Reset != (previous is null || (resume && previous.Rows.Count == 0))
            || (delta.Reset && (delta.Removed.Count != 0 || delta.Changed.Count != 0 || delta.Moved.Count != 0))
            || (resume && delta.Changed.Count != 0))
        {
            throw new AssertFailureException("live-delta-shape", $"invalid delta for digest {delta.Digest}, reset={delta.Reset}, resume={resume}");
        }

        var rows = delta.Reset ? new List<LiveRowSnapshot>() : previous!.Rows.ToList();
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in delta.Removed)
        {
            if (!touched.Add(id) || rows.RemoveAll(row => row.Id == id) != 1)
            {
                throw new AssertFailureException("live-remove", $"duplicate or unknown removal {id}");
            }
        }

        foreach (var change in delta.Changed)
        {
            var index = rows.FindIndex(row => row.Id == change.Id);
            if (!touched.Add(change.Id) || index < 0 || rows[index].Hash == change.Hash)
            {
                throw new AssertFailureException("live-change", $"duplicate, unknown or unchanged row {change.Id}");
            }

            rows[index] = ApplyChange(rows[index], change);
        }

        foreach (var put in delta.Put)
        {
            var index = rows.FindIndex(row => row.Id == put.Id);
            if (!touched.Add(put.Id) || (index >= 0 && (!resume || rows[index].Hash == put.Hash)))
            {
                throw new AssertFailureException("live-put", $"unexpected put for {put.Id}");
            }

            if (index < 0)
            {
                rows.Add(put);
            }
            else
            {
                rows[index] = put;
            }
        }

        var moved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var move in delta.Moved)
        {
            var index = rows.FindIndex(row => row.Id == move.Id);
            if (index < 0 || !moved.Add(move.Id))
            {
                throw new AssertFailureException("live-move", $"unknown or duplicate move {move.Id}");
            }

            var row = rows[index];
            rows.RemoveAt(index);
            var target = move.AfterId is null ? 0 : rows.FindIndex(item => item.Id == move.AfterId) + 1;
            if (move.AfterId is not null && target == 0)
            {
                throw new AssertFailureException("live-move", $"invalid anchor {move.AfterId} for {move.Id}");
            }

            rows.Insert(target, row);
        }

        var digest = LiveCanonical.QueryDigest(delta.Total, rows);
        if (digest != delta.Digest)
        {
            throw new AssertFailureException("live-replay-digest", $"replayed [{string.Join(",", rows.Select(static row => row.Id))}] with total {delta.Total}", delta.Digest, digest);
        }

        return new LiveQuerySnapshot(digest, rows, delta.Total);
    }

    private static LiveRowSnapshot ApplyChange(LiveRowSnapshot row, LiveRowChange change)
    {
        var data = new JsonObject();
        foreach (var (key, value) in row.Data)
        {
            data[key] = JsonNode.Parse(value.GetRawText());
        }

        var createdAt = row.CreatedAt;
        var updatedAt = row.UpdatedAt;
        foreach (var op in change.Ops)
        {
            var (path, value) = FieldParts(op);
            if (path is ["createdAt"] && value is { } created)
            {
                createdAt = created.GetDateTimeOffset();
            }
            else if (path is ["updatedAt"] && value is { } updated)
            {
                updatedAt = updated.GetDateTimeOffset();
            }
            else
            {
                ApplyField(data, path, value);
            }
        }

        var nextData = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in data)
        {
            nextData[key] = EngineHelpers.ParseElement(value?.ToJsonString() ?? "null");
        }

        var next = LiveCanonical.ToLiveRow(new StoredDocument(row.Id, createdAt, updatedAt, nextData));
        if (next.Hash != change.Hash)
        {
            throw new AssertFailureException("live-replay-hash", $"field operations for {row.Id} produced the wrong row hash", change.Hash, next.Hash);
        }

        return next;
    }

    private static (IReadOnlyList<string> Path, JsonElement? Value) FieldParts(LiveFieldOp op) => op switch
    {
        LiveFieldSet set => (set.Path, set.Value),
        LiveFieldUnset unset => (unset.Path, null),
    };

    private static void ApplyField(JsonObject data, IReadOnlyList<string> path, JsonElement? value)
    {
        if (path.Count < 2 || path[0] != "data")
        {
            throw new AssertFailureException("live-field-path", $"invalid field path [{string.Join(",", path)}]");
        }

        var current = data;
        for (var i = 1; i < path.Count - 1; i++)
        {
            current = current[path[i]] as JsonObject
                ?? throw new AssertFailureException("live-field-path", $"missing parent for [{string.Join(",", path)}]");
        }

        if (value is { } set)
        {
            current[path[^1]] = JsonNode.Parse(set.GetRawText());
        }
        else if (!current.Remove(path[^1]))
        {
            throw new AssertFailureException("live-field-unset", $"missing field [{string.Join(",", path)}]");
        }
    }
}
