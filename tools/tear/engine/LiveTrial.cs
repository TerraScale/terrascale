using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Live;

namespace TerraScale.TearHost;

public sealed class LiveTrial : ITearTest
{
    private readonly DocumentEngine _engine;
    private readonly TrialClock _clock;
    private readonly string _directory;
    private readonly string _rootDirectory;
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);
    private LiveQuerySnapshot? _previous;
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
            trial._previous = await EngineHelpers.LiveSnapshotAsync(engine).ConfigureAwait(false);
        }
        catch
        {
            await trial.DisposeCoreAsync().ConfigureAwait(false);
            throw;
        }

        return trial;
    }

    public void SyncClock(ulong nowNs) => _clock.Sync(nowNs);

    public async Task<JsonElement> ChoicesAsync()
    {
        var docs = await EngineHelpers.QueryItemsAsync(_engine).ConfigureAwait(false);
        var byId = new Dictionary<string, TerraScale.Engine.Query.StoredDocument>(StringComparer.Ordinal);
        for (var i = 0; i < docs.Count; i++)
        {
            byId[docs[i].Id] = docs[i];
        }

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
                }, weight: 2));
                continue;
            }

            var score = current.Data.TryGetValue("score", out var scoreElement) && scoreElement.ValueKind == JsonValueKind.Number
                ? scoreElement.GetInt32()
                : 0;
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "patch",
                ["id"] = id,
                ["doc"] = new JsonObject { ["score"] = (score + 1) % 4 },
            }, weight: 2));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "patch",
                ["id"] = id,
                ["doc"] = new JsonObject
                {
                    ["meta"] = new JsonObject
                    {
                        ["x"] = count + 1,
                        ["y"] = id,
                    },
                },
            }, weight: 1));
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
            }, weight: 1));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "delete",
                ["id"] = id,
            }, weight: 1));
        }

        choices.Add(Choice(new JsonObject
        {
            ["op"] = "advance",
            ["ms"] = 3,
        }, weight: 1));
        return EngineHelpers.ToElement(new JsonObject { ["choices"] = choices });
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
                var payload = EngineHelpers.ParseElement(action.GetProperty("doc").GetRawText());
                var outcome = await _engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, payload, id).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(outcome, "create " + id);
                Bump(id);
                break;
            }

            case "patch":
            {
                var payload = EngineHelpers.ParseElement(action.GetProperty("doc").GetRawText());
                var outcome = await _engine.UpdateDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, payload, partial: true).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(outcome, "patch " + id);
                Bump(id);
                break;
            }

            case "replace":
            {
                var payload = EngineHelpers.ParseElement(action.GetProperty("doc").GetRawText());
                var outcome = await _engine.UpdateDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, payload, partial: false).ConfigureAwait(false);
                _ = EngineHelpers.RequireStored(outcome, "replace " + id);
                Bump(id);
                break;
            }

            case "delete":
            {
                var outcome = await _engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id).ConfigureAwait(false);
                _ = EngineHelpers.RequireDeleted(outcome, "delete " + id);
                Bump(id);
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

        var live = await EvaluateAsync().ConfigureAwait(false);
        var result = new JsonObject
        {
            ["op"] = op,
            ["id"] = id,
            ["docs"] = live.Rows.Count,
        };
        return EngineHelpers.ToElement(result);
    }

    public async Task<JsonElement> SettleAsync()
    {
        var live = await EngineHelpers.LiveSnapshotAsync(_engine).ConfigureAwait(false);
        return EngineHelpers.ToElement(EngineHelpers.SnapshotJson(live));
    }

    public async Task CheckAsync()
    {
        var live = await EngineHelpers.LiveSnapshotAsync(_engine).ConfigureAwait(false);
        var full = EngineHelpers.FullSnapshot(await EngineHelpers.QueryItemsAsync(_engine).ConfigureAwait(false));
        EngineHelpers.AssertSnapshotsEqual(full, live, "live-equals-full");
        if (_previous is null)
        {
            _previous = live;
            return;
        }

        EngineHelpers.AssertSnapshotsEqual(_previous, live, "live-stable");
    }

    public async ValueTask DisposeAsync() => await DisposeCoreAsync().ConfigureAwait(false);

    private async Task<LiveQuerySnapshot> EvaluateAsync()
    {
        var live = await EngineHelpers.LiveSnapshotAsync(_engine).ConfigureAwait(false);
        var full = EngineHelpers.FullSnapshot(await EngineHelpers.QueryItemsAsync(_engine).ConfigureAwait(false));
        EngineHelpers.AssertSnapshotsEqual(full, live, "live-equals-full");
        var delta = LiveOrderDiffer.ComputeDelta(_previous, live);
        var applied = ApplyDelta(_previous, delta, Bug);
        EngineHelpers.AssertSnapshotsEqual(live, applied, "apply-diff-equals-live");
        _previous = live;
        return live;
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

    private static JsonObject Choice(JsonObject action, int weight) =>
        new()
        {
            ["weight"] = weight,
            ["action"] = action,
        };

    private static LiveQuerySnapshot ApplyDelta(LiveQuerySnapshot? previous, LiveQueryDelta? delta, bool bug)
    {
        if (delta is null)
        {
            return previous ?? throw new DefectException("delta is null without a previous snapshot");
        }

        if (delta.Reset || previous is null)
        {
            var rows = bug ? new List<LiveRowSnapshot>() : delta.Put.ToList();
            return new LiveQuerySnapshot(delta.Digest, rows, delta.Total);
        }

        var removed = new HashSet<string>(delta.Removed, StringComparer.Ordinal);
        var order = new List<string>();
        var byId = new Dictionary<string, LiveRowSnapshot>(StringComparer.Ordinal);
        for (var i = 0; i < previous.Rows.Count; i++)
        {
            var row = previous.Rows[i];
            if (removed.Contains(row.Id))
            {
                continue;
            }

            byId[row.Id] = row;
            order.Add(row.Id);
        }

        var putIds = new HashSet<string>(StringComparer.Ordinal);
        if (!bug)
        {
            for (var i = 0; i < delta.Put.Count; i++)
            {
                var put = delta.Put[i];
                putIds.Add(put.Id);
                byId[put.Id] = put;
                if (!order.Contains(put.Id))
                {
                    order.Add(put.Id);
                }
            }
        }
        else
        {
            for (var i = 0; i < delta.Put.Count; i++)
            {
                putIds.Add(delta.Put[i].Id);
            }
        }

        for (var i = 0; i < delta.Changed.Count; i++)
        {
            var change = delta.Changed[i];
            if (byId.TryGetValue(change.Id, out var existing))
            {
                byId[change.Id] = ApplyChange(existing, change);
            }
        }

        for (var i = 0; i < delta.Moved.Count; i++)
        {
            var move = delta.Moved[i];
            if (bug && putIds.Contains(move.Id))
            {
                continue;
            }

            if (!byId.ContainsKey(move.Id))
            {
                continue;
            }

            order.Remove(move.Id);
            var index = move.AfterId is null ? 0 : order.IndexOf(move.AfterId) + 1;
            if (move.AfterId is not null && index == 0)
            {
                order.Add(move.Id);
            }
            else
            {
                order.Insert(index, move.Id);
            }
        }

        var rows2 = new List<LiveRowSnapshot>(order.Count);
        for (var i = 0; i < order.Count; i++)
        {
            rows2.Add(byId[order[i]]);
        }

        return new LiveQuerySnapshot(delta.Digest, rows2, delta.Total);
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
        for (var i = 0; i < change.Ops.Count; i++)
        {
            switch (change.Ops[i])
            {
                case LiveFieldSet set:
                    if (set.Path.Count == 1 && set.Path[0] == "createdAt")
                    {
                        createdAt = set.Value.GetDateTimeOffset();
                    }
                    else if (set.Path.Count == 1 && set.Path[0] == "updatedAt")
                    {
                        updatedAt = set.Value.GetDateTimeOffset();
                    }
                    else
                    {
                        ApplySet(data, set.Path, JsonNode.Parse(set.Value.GetRawText()));
                    }

                    break;
                case LiveFieldUnset unset:
                    ApplyUnset(data, unset.Path);
                    break;
            }
        }

        var nextData = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in data)
        {
            nextData[key] = EngineHelpers.ParseElement(value?.ToJsonString() ?? "null");
        }

        return row with { Hash = change.Hash, CreatedAt = createdAt, UpdatedAt = updatedAt, Data = nextData };
    }

    private static void ApplySet(JsonObject data, IReadOnlyList<string> path, JsonNode? value)
    {
        if (path.Count < 2 || path[0] != "data")
        {
            return;
        }

        var current = data;
        for (var i = 1; i < path.Count - 1; i++)
        {
            if (current[path[i]] is JsonObject child)
            {
                current = child;
            }
            else
            {
                var created = new JsonObject();
                current[path[i]] = created;
                current = created;
            }
        }

        current[path[^1]] = value;
    }

    private static void ApplyUnset(JsonObject data, IReadOnlyList<string> path)
    {
        if (path.Count < 2 || path[0] != "data")
        {
            return;
        }

        var current = data;
        for (var i = 1; i < path.Count - 1; i++)
        {
            if (current[path[i]] is JsonObject child)
            {
                current = child;
            }
            else
            {
                return;
            }
        }

        current.Remove(path[^1]);
    }
}
