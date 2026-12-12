using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;

namespace TerraScale.TearHost;

public sealed class ConditionalConcurrencyTrial : ITearTest
{
    private static readonly string[] Keys = ["d0", "d1"];

    private readonly DocumentEngine _engine;
    private readonly TrialClock _clock;
    private readonly string _directory;
    private readonly string _rootDirectory;
    private readonly Dictionary<string, StoredDocument> _snapshot = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _staleTokens = new(StringComparer.Ordinal);
    private int _seq;
    private bool _closed;

    private ConditionalConcurrencyTrial(DocumentEngine engine, TrialClock clock, string directory, string rootDirectory)
    {
        _engine = engine;
        _clock = clock;
        _directory = directory;
        _rootDirectory = rootDirectory;
    }

    public string Id => "conditional-concurrency";

    public int MaxConcurrency => 8;

    private enum StepKind
    {
        Insert,
        Patch,
        Delete,
        CondUpdate,
        CondDelete,
    }

    private enum OutcomeKind
    {
        Stored,
        Deleted,
        NotFound,
        Conflict,
        PreconditionFailed,
    }

    private sealed record AtomicStep(
        StepKind Kind,
        string Id,
        JsonElement? Payload,
        bool Partial,
        DateTimeOffset? ExpectedUpdatedAt,
        OutcomeKind Outcome,
        StoredDocument? Stored,
        DateTimeOffset? CurrentUpdatedAt,
        int DependsOnIndex);

    private sealed record ActionExecution(
        string Op,
        string Id,
        string? ExpectedToken,
        bool Stale,
        string Summary,
        bool ConditionalWon,
        IReadOnlyList<AtomicStep> Steps);

    private readonly record struct ModelState(
        bool Exists,
        IReadOnlyDictionary<string, JsonElement>? Data,
        DateTimeOffset UpdatedAt);

    public static async Task<ConditionalConcurrencyTrial> OpenAsync(TearRequest request)
    {
        var root = Path.Combine(request.DataDir, "conditional-concurrency");
        var directory = Path.Combine(root, "engine");
        await EngineHelpers.PrepareDirectoryAsync(directory).ConfigureAwait(false);
        var clock = new TrialClock(request.NowNs);
        var engine = new DocumentEngine(directory, clock.Provider, "cond-node", 4);
        var trial = new ConditionalConcurrencyTrial(engine, clock, directory, root);
        try
        {
            await EngineHelpers.CreateItemsCollectionAsync(engine).ConfigureAwait(false);
            await trial.RefreshAndVerifyViewsAsync().ConfigureAwait(false);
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
        var choices = new JsonArray();
        foreach (var id in Keys)
        {
            var tag = ++_seq;
            if (!_snapshot.TryGetValue(id, out var current))
            {
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "insert",
                    ["id"] = id,
                    ["doc"] = MakePayload(id, tag),
                }, weight: 5));
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "delete",
                    ["id"] = id,
                }, weight: 1));
                continue;
            }

            var token = current.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "cond-update",
                ["id"] = id,
                ["expected"] = token,
                ["partial"] = false,
                ["doc"] = MakePayload(id, tag),
            }, weight: 5));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "cond-update",
                ["id"] = id,
                ["expected"] = token,
                ["partial"] = true,
                ["doc"] = new JsonObject
                {
                    ["score"] = (tag % 7) + 1,
                    ["flag"] = tag % 2 == 0,
                },
            }, weight: 4));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "cond-delete",
                ["id"] = id,
                ["expected"] = token,
            }, weight: 4));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "patch",
                ["id"] = id,
                ["doc"] = new JsonObject
                {
                    ["score"] = (tag % 5) + 10,
                    ["title"] = $"p-{id}-{tag}",
                },
            }, weight: 3));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "delete",
                ["id"] = id,
            }, weight: 2));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "delete-recreate",
                ["id"] = id,
                ["doc"] = MakePayload(id, tag + 1000),
            }, weight: 3));
            choices.Add(Choice(new JsonObject
            {
                ["op"] = "insert",
                ["id"] = id,
                ["doc"] = MakePayload(id, tag + 2000),
            }, weight: 2));

            if (_staleTokens.TryGetValue(id, out var stale) && !string.Equals(stale, token, StringComparison.Ordinal))
            {
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "cond-update-stale",
                    ["id"] = id,
                    ["expected"] = stale,
                    ["doc"] = new JsonObject { ["score"] = 99 },
                }, weight: 1));
                choices.Add(Choice(new JsonObject
                {
                    ["op"] = "cond-delete-stale",
                    ["id"] = id,
                    ["expected"] = stale,
                }, weight: 1));
            }
        }

        choices.Add(Choice(new JsonObject
        {
            ["op"] = "advance",
            ["ms"] = 2,
        }, weight: 1));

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

        var before = new Dictionary<string, StoredDocument>(_snapshot, StringComparer.Ordinal);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new Task<ActionExecution>[actions.Count];
        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            tasks[i] = Task.Run(async () =>
            {
                await start.Task.ConfigureAwait(false);
                return await ExecuteActionAsync(action).ConfigureAwait(false);
            });
        }

        start.SetResult();
        var executions = await Task.WhenAll(tasks).ConfigureAwait(false);

        var winnersByToken = new Dictionary<(string Id, string Token), int>();
        foreach (var exec in executions)
        {
            if (exec.Stale && exec.ConditionalWon)
            {
                throw new AssertFailureException(
                    "conditional-stale-winner",
                    $"stale conditional op {exec.Op} on {exec.Id} succeeded with token {exec.ExpectedToken}");
            }

            if (exec.ExpectedToken is not null && exec.ConditionalWon)
            {
                var key = (exec.Id, exec.ExpectedToken);
                var next = winnersByToken.TryGetValue(key, out var count) ? count + 1 : 1;
                winnersByToken[key] = next;
                if (next > 1)
                {
                    throw new AssertFailureException(
                        "conditional-double-winner",
                        $"multiple conditional operations ({next}) won for {exec.Id} with expectedUpdatedAt={exec.ExpectedToken}");
                }
            }
        }

        var after = await ReadAndVerifyViewsAsync().ConfigureAwait(false);

        foreach (var id in Keys)
        {
            var stepsForKey = new List<AtomicStep>();
            foreach (var exec in executions)
            {
                if (!string.Equals(exec.Id, id, StringComparison.Ordinal) || exec.Steps.Count == 0)
                {
                    continue;
                }

                var baseIndex = stepsForKey.Count;
                for (var j = 0; j < exec.Steps.Count; j++)
                {
                    var step = exec.Steps[j];
                    var dep = step.DependsOnIndex >= 0 ? baseIndex + step.DependsOnIndex : -1;
                    stepsForKey.Add(step with { DependsOnIndex = dep });
                }
            }

            if (stepsForKey.Count == 0)
            {
                AssertKeyUnchanged(id, before, after);
                continue;
            }

            VerifyLinearizable(id, before, after, stepsForKey);
        }

        foreach (var (id, prevDoc) in before)
        {
            if (!after.TryGetValue(id, out var curDoc) || curDoc.UpdatedAt != prevDoc.UpdatedAt)
            {
                _staleTokens[id] = prevDoc.UpdatedAt.ToString("O", CultureInfo.InvariantCulture);
            }
        }

        _snapshot.Clear();
        foreach (var (id, doc) in after)
        {
            _snapshot[id] = doc;
        }

        var results = new JsonElement[executions.Length];
        for (var i = 0; i < executions.Length; i++)
        {
            results[i] = EngineHelpers.ToElement(new JsonObject
            {
                ["op"] = executions[i].Op,
                ["id"] = executions[i].Id,
                ["outcome"] = executions[i].Summary,
                ["docs"] = _snapshot.Count,
            });
        }

        return results;
    }

    public async Task<JsonElement> SettleAsync()
    {
        var live = await EngineHelpers.LiveSnapshotAsync(_engine).ConfigureAwait(false);
        return EngineHelpers.ToElement(EngineHelpers.SnapshotJson(live));
    }

    public async Task CheckAsync()
    {
        var observed = await ReadAndVerifyViewsAsync().ConfigureAwait(false);
        if (observed.Count != _snapshot.Count)
        {
            throw new AssertFailureException("conditional-stable", $"doc count changed at quiet: {_snapshot.Count} -> {observed.Count}");
        }

        foreach (var (id, expected) in _snapshot)
        {
            if (!observed.TryGetValue(id, out var actual)
                || actual.UpdatedAt != expected.UpdatedAt
                || actual.CreatedAt != expected.CreatedAt
                || !EngineHelpers.DataEquals(expected.Data, actual.Data))
            {
                throw new AssertFailureException("conditional-stable", $"doc {id} drifted at quiet");
            }
        }
    }

    public async ValueTask DisposeAsync() => await DisposeCoreAsync().ConfigureAwait(false);

    private async Task<ActionExecution> ExecuteActionAsync(JsonElement action)
    {
        var op = ReadString(action, "op");
        var id = ReadString(action, "id");
        switch (op)
        {
            case "insert":
            {
                var payload = action.GetProperty("doc").Clone();
                var outcome = await _engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, payload, id).ConfigureAwait(false);
                var (kind, stored, summary) = outcome switch
                {
                    StoredDocument doc => (OutcomeKind.Stored, doc, "stored"),
                    UniqueConstraintFailure => (OutcomeKind.Conflict, (StoredDocument?)null, "conflict"),
                    CollectionNotFound m => throw new AssertFailureException("insert", $"collection '{m.Name}' not found"),
                    DocumentNotFound m => throw new AssertFailureException("insert", $"doc '{m.Id}' not found"),
                    EngineValidationFailure v => throw new AssertFailureException("insert", v.Message),
                    ForeignKeyFailure fk => throw new AssertFailureException("insert", fk.Detail),
                    StorageFailure f => throw new DefectException("insert: " + f.Detail),
                };
                var step = new AtomicStep(StepKind.Insert, id, payload, false, null, kind, stored, null, -1);
                return new ActionExecution(op, id, null, false, summary, false, [step]);
            }

            case "patch":
            {
                var payload = action.GetProperty("doc").Clone();
                var outcome = await _engine.UpdateDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, payload, partial: true).ConfigureAwait(false);
                var (kind, stored, summary) = outcome switch
                {
                    StoredDocument doc => (OutcomeKind.Stored, doc, "stored"),
                    DocumentNotFound => (OutcomeKind.NotFound, (StoredDocument?)null, "not-found"),
                    CollectionNotFound m => throw new AssertFailureException("patch", $"collection '{m.Name}' not found"),
                    EngineValidationFailure v => throw new AssertFailureException("patch", v.Message),
                    UniqueConstraintFailure u => throw new AssertFailureException("patch", u.Detail),
                    ForeignKeyFailure fk => throw new AssertFailureException("patch", fk.Detail),
                    StorageFailure f => throw new DefectException("patch: " + f.Detail),
                };
                var step = new AtomicStep(StepKind.Patch, id, payload, true, null, kind, stored, null, -1);
                return new ActionExecution(op, id, null, false, summary, false, [step]);
            }

            case "delete":
            {
                var outcome = await _engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id).ConfigureAwait(false);
                var (kind, summary) = outcome switch
                {
                    DocumentDeleted => (OutcomeKind.Deleted, "deleted"),
                    DocumentNotFound => (OutcomeKind.NotFound, "not-found"),
                    CollectionNotFound m => throw new AssertFailureException("delete", $"collection '{m.Name}' not found"),
                    ForeignKeyFailure fk => throw new AssertFailureException("delete", fk.Detail),
                    StorageFailure f => throw new DefectException("delete: " + f.Detail),
                };
                var step = new AtomicStep(StepKind.Delete, id, null, false, null, kind, null, null, -1);
                return new ActionExecution(op, id, null, false, summary, false, [step]);
            }

            case "delete-recreate":
            {
                var delOutcome = await _engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id).ConfigureAwait(false);
                var delKind = delOutcome switch
                {
                    DocumentDeleted => OutcomeKind.Deleted,
                    DocumentNotFound => OutcomeKind.NotFound,
                    CollectionNotFound m => throw new AssertFailureException("delete-recreate", $"collection '{m.Name}' not found"),
                    ForeignKeyFailure fk => throw new AssertFailureException("delete-recreate", fk.Detail),
                    StorageFailure f => throw new DefectException("delete-recreate delete: " + f.Detail),
                };
                var payload = action.GetProperty("doc").Clone();
                var insOutcome = await _engine.InsertDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, payload, id).ConfigureAwait(false);
                var (insKind, stored) = insOutcome switch
                {
                    StoredDocument doc => (OutcomeKind.Stored, (StoredDocument?)doc),
                    UniqueConstraintFailure => (OutcomeKind.Conflict, (StoredDocument?)null),
                    CollectionNotFound m => throw new AssertFailureException("delete-recreate", $"collection '{m.Name}' not found"),
                    DocumentNotFound m => throw new AssertFailureException("delete-recreate", $"doc '{m.Id}' not found"),
                    EngineValidationFailure v => throw new AssertFailureException("delete-recreate", v.Message),
                    ForeignKeyFailure fk => throw new AssertFailureException("delete-recreate", fk.Detail),
                    StorageFailure f => throw new DefectException("delete-recreate insert: " + f.Detail),
                };
                var delStep = new AtomicStep(StepKind.Delete, id, null, false, null, delKind, null, null, -1);
                var insStep = new AtomicStep(StepKind.Insert, id, payload, false, null, insKind, stored, null, 0);
                return new ActionExecution(op, id, null, false, $"{delKind}/{insKind}", false, [delStep, insStep]);
            }

            case "cond-update":
            case "cond-update-stale":
            {
                var token = ReadString(action, "expected");
                var expected = DateTimeOffset.Parse(token, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                var partial = op == "cond-update-stale" || action.GetProperty("partial").GetBoolean();
                var payload = action.GetProperty("doc").Clone();
                var outcome = await _engine.UpdateDocumentConditionalAsync(
                    EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, payload, partial, token).ConfigureAwait(false);
                var (kind, stored, current, summary) = outcome switch
                {
                    StoredDocument doc => (OutcomeKind.Stored, (StoredDocument?)doc, (DateTimeOffset?)null, "stored"),
                    PreconditionFailed pf => (OutcomeKind.PreconditionFailed, (StoredDocument?)null, (DateTimeOffset?)pf.CurrentUpdatedAt, "precondition-failed"),
                    DocumentNotFound => (OutcomeKind.NotFound, (StoredDocument?)null, (DateTimeOffset?)null, "not-found"),
                    CollectionNotFound m => throw new AssertFailureException(op, $"collection '{m.Name}' not found"),
                    EngineValidationFailure v => throw new AssertFailureException(op, v.Message),
                    UniqueConstraintFailure u => throw new AssertFailureException(op, u.Detail),
                    ForeignKeyFailure fk => throw new AssertFailureException(op, fk.Detail),
                    StorageFailure f => throw new DefectException($"{op}: " + f.Detail),
                };
                var step = new AtomicStep(StepKind.CondUpdate, id, payload, partial, expected, kind, stored, current, -1);
                return new ActionExecution(op, id, token, op == "cond-update-stale", summary, kind == OutcomeKind.Stored, [step]);
            }

            case "cond-delete":
            case "cond-delete-stale":
            {
                var token = ReadString(action, "expected");
                var expected = DateTimeOffset.Parse(token, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                var outcome = await _engine.DeleteDocumentConditionalAsync(
                    EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id, token).ConfigureAwait(false);
                var (kind, current, summary) = outcome switch
                {
                    DocumentDeleted => (OutcomeKind.Deleted, (DateTimeOffset?)null, "deleted"),
                    PreconditionFailed pf => (OutcomeKind.PreconditionFailed, (DateTimeOffset?)pf.CurrentUpdatedAt, "precondition-failed"),
                    DocumentNotFound => (OutcomeKind.NotFound, (DateTimeOffset?)null, "not-found"),
                    CollectionNotFound m => throw new AssertFailureException(op, $"collection '{m.Name}' not found"),
                    EngineValidationFailure v => throw new AssertFailureException(op, v.Message),
                    ForeignKeyFailure fk => throw new AssertFailureException(op, fk.Detail),
                    StorageFailure f => throw new DefectException($"{op}: " + f.Detail),
                };
                var step = new AtomicStep(StepKind.CondDelete, id, null, false, expected, kind, null, current, -1);
                return new ActionExecution(op, id, token, op == "cond-delete-stale", summary, kind == OutcomeKind.Deleted, [step]);
            }

            case "advance":
            {
                var ms = action.TryGetProperty("ms", out var msElement) && msElement.TryGetInt64(out var value) ? value : 1;
                _clock.Advance(ms);
                return new ActionExecution(op, string.Empty, null, false, "advanced", false, []);
            }

            default:
                throw new DefectException("unknown conditional-concurrency op '" + op + "'");
        }
    }

    private static void AssertKeyUnchanged(
        string id,
        Dictionary<string, StoredDocument> before,
        Dictionary<string, StoredDocument> after)
    {
        var had = before.TryGetValue(id, out var prev);
        var has = after.TryGetValue(id, out var cur);
        if (had != has || (had && (prev!.UpdatedAt != cur!.UpdatedAt || !EngineHelpers.DataEquals(prev.Data, cur.Data))))
        {
            throw new AssertFailureException("conditional-unchanged", $"untouched key {id} changed during round");
        }
    }

    private static void VerifyLinearizable(
        string id,
        Dictionary<string, StoredDocument> before,
        Dictionary<string, StoredDocument> after,
        IReadOnlyList<AtomicStep> steps)
    {
        var initial = before.TryGetValue(id, out var initDoc)
            ? new ModelState(true, initDoc.Data, initDoc.UpdatedAt)
            : new ModelState(false, null, default);
        var target = after.TryGetValue(id, out var finalDoc)
            ? new ModelState(true, finalDoc.Data, finalDoc.UpdatedAt)
            : new ModelState(false, null, default);

        var used = new bool[steps.Count];
        if (SearchLinearization(steps, used, 0, initial, target))
        {
            return;
        }

        var detail = string.Join(", ", steps.Select(static s => $"{s.Kind}:{s.Outcome}"));
        throw new AssertFailureException(
            "conditional-linearizability",
            $"no valid linearization for {id} with steps [{detail}], initialExists={initial.Exists}, finalExists={target.Exists}");
    }

    private static bool SearchLinearization(
        IReadOnlyList<AtomicStep> steps,
        bool[] used,
        int depth,
        ModelState state,
        ModelState target)
    {
        if (depth == steps.Count)
        {
            return state.Exists == target.Exists
                && (!state.Exists || (state.UpdatedAt == target.UpdatedAt && EngineHelpers.DataEquals(state.Data!, target.Data!)));
        }

        for (var i = 0; i < steps.Count; i++)
        {
            if (used[i])
            {
                continue;
            }

            var step = steps[i];
            if (step.DependsOnIndex >= 0 && !used[step.DependsOnIndex])
            {
                continue;
            }

            if (!TryTransition(state, step, out var next))
            {
                continue;
            }

            used[i] = true;
            if (SearchLinearization(steps, used, depth + 1, next, target))
            {
                return true;
            }

            used[i] = false;
        }

        return false;
    }

    private static bool TryTransition(ModelState state, AtomicStep step, out ModelState next)
    {
        next = state;
        switch (step.Kind)
        {
            case StepKind.Insert:
                if (state.Exists)
                {
                    return step.Outcome == OutcomeKind.Conflict;
                }

                if (step.Outcome != OutcomeKind.Stored || step.Stored is null)
                {
                    return false;
                }

                if (!EngineHelpers.DataEquals(step.Stored.Data, PayloadMap(step.Payload!.Value)))
                {
                    return false;
                }

                next = new ModelState(true, step.Stored.Data, step.Stored.UpdatedAt);
                return true;

            case StepKind.Patch:
                if (!state.Exists)
                {
                    return step.Outcome == OutcomeKind.NotFound;
                }

                if (step.Outcome != OutcomeKind.Stored || step.Stored is null || step.Stored.UpdatedAt <= state.UpdatedAt)
                {
                    return false;
                }

                if (!EngineHelpers.DataEquals(step.Stored.Data, MergeData(state.Data!, step.Payload!.Value)))
                {
                    return false;
                }

                next = new ModelState(true, step.Stored.Data, step.Stored.UpdatedAt);
                return true;

            case StepKind.Delete:
                if (!state.Exists)
                {
                    return step.Outcome == OutcomeKind.NotFound;
                }

                if (step.Outcome != OutcomeKind.Deleted)
                {
                    return false;
                }

                next = new ModelState(false, null, default);
                return true;

            case StepKind.CondUpdate:
                if (!state.Exists)
                {
                    return step.Outcome == OutcomeKind.NotFound;
                }

                if (state.UpdatedAt != step.ExpectedUpdatedAt!.Value)
                {
                    return step.Outcome == OutcomeKind.PreconditionFailed
                        && step.CurrentUpdatedAt == state.UpdatedAt;
                }

                if (step.Outcome != OutcomeKind.Stored || step.Stored is null || step.Stored.UpdatedAt <= state.UpdatedAt)
                {
                    return false;
                }

                var expectedData = step.Partial
                    ? MergeData(state.Data!, step.Payload!.Value)
                    : PayloadMap(step.Payload!.Value);
                if (!EngineHelpers.DataEquals(step.Stored.Data, expectedData))
                {
                    return false;
                }

                next = new ModelState(true, step.Stored.Data, step.Stored.UpdatedAt);
                return true;

            case StepKind.CondDelete:
                if (!state.Exists)
                {
                    return step.Outcome == OutcomeKind.NotFound;
                }

                if (state.UpdatedAt != step.ExpectedUpdatedAt!.Value)
                {
                    return step.Outcome == OutcomeKind.PreconditionFailed
                        && step.CurrentUpdatedAt == state.UpdatedAt;
                }

                if (step.Outcome != OutcomeKind.Deleted)
                {
                    return false;
                }

                next = new ModelState(false, null, default);
                return true;

            default:
                return false;
        }
    }

    private static Dictionary<string, JsonElement> PayloadMap(JsonElement payload)
    {
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in payload.EnumerateObject())
        {
            map[prop.Name] = prop.Value;
        }

        return map;
    }

    private static Dictionary<string, JsonElement> MergeData(
        IReadOnlyDictionary<string, JsonElement> existing,
        JsonElement patch)
    {
        var merged = new Dictionary<string, JsonElement>(existing, StringComparer.Ordinal);
        foreach (var prop in patch.EnumerateObject())
        {
            merged[prop.Name] = prop.Value;
        }

        return merged;
    }

    private async Task RefreshAndVerifyViewsAsync()
    {
        var current = await ReadAndVerifyViewsAsync().ConfigureAwait(false);
        _snapshot.Clear();
        foreach (var (id, doc) in current)
        {
            _snapshot[id] = doc;
        }
    }

    private async Task<Dictionary<string, StoredDocument>> ReadAndVerifyViewsAsync()
    {
        var queried = await EngineHelpers.QueryItemsAsync(_engine).ConfigureAwait(false);
        var byId = queried.ToDictionary(static d => d.Id, StringComparer.Ordinal);
        foreach (var id in Keys)
        {
            var outcome = await _engine.GetDocumentAsync(EngineHelpers.DatabaseKey, EngineHelpers.CollectionName, id).ConfigureAwait(false);
            switch (outcome)
            {
                case StoredDocument doc:
                    if (!byId.TryGetValue(id, out var listed)
                        || listed.UpdatedAt != doc.UpdatedAt
                        || listed.CreatedAt != doc.CreatedAt
                        || !EngineHelpers.DataEquals(listed.Data, doc.Data))
                    {
                        throw new AssertFailureException("conditional-view-mismatch", $"GetDocumentAsync and QueryAsync disagreed on {id}");
                    }

                    break;
                case DocumentNotFound:
                    if (byId.ContainsKey(id))
                    {
                        throw new AssertFailureException("conditional-view-mismatch", $"QueryAsync returned {id} but GetDocumentAsync returned not-found");
                    }

                    break;
                case CollectionNotFound m:
                    throw new AssertFailureException("conditional-view", $"collection '{m.Name}' not found");
                case EngineValidationFailure v:
                    throw new AssertFailureException("conditional-view", v.Message);
                case StorageFailure f:
                    throw new DefectException("get document: " + f.Detail);
            }
        }

        var live = await EngineHelpers.LiveSnapshotAsync(_engine).ConfigureAwait(false);
        EngineHelpers.AssertSnapshotsEqual(EngineHelpers.FullSnapshot(queried), live, "conditional-live-mismatch");
        return byId;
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

    private static JsonObject MakePayload(string id, int tag) =>
        new()
        {
            ["title"] = $"c-{id}-{tag}",
            ["score"] = tag % 6,
            ["flag"] = tag % 2 == 0,
            ["meta"] = new JsonObject
            {
                ["x"] = tag,
                ["y"] = id,
            },
        };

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
}
