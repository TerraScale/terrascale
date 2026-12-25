using System.Text.Json;
using System.Text.Json.Nodes;

namespace TerraScale.TearHost;

public static class HostServer
{
    public static async Task ServeAsync()
    {
        var channel = new ChunkedChannel(await ChannelFactory.OpenAsync(CancellationToken.None).ConfigureAwait(false));
        await using (channel.ConfigureAwait(false))
        {
            var server = new Server(channel);
            await server.RunAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private sealed class Server(ChunkedChannel channel)
    {
        private readonly List<(long Id, JsonElement Action)> _roundBatch = [];
        private ITearTest? _trial;
        private string? _nodeName;
        private ulong _nowNs;
        private ulong _roundNowNs;
        private int _expectedRoundCalls = 1;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (await channel.ReadFrameAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    var (frames, stop) = await HandleLineAsync(line).ConfigureAwait(false);
                    for (var i = 0; i < frames.Count; i++)
                    {
                        await channel.WriteFrameAsync(frames[i], cancellationToken).ConfigureAwait(false);
                    }

                    if (stop)
                    {
                        break;
                    }
                }
            }
            finally
            {
                if (_trial is not null)
                {
                    await _trial.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private async Task<(IReadOnlyList<string> Frames, bool Stop)> HandleLineAsync(string line)
        {
            TearRequest request;
            try
            {
                request = Protocol.Decode(line);
            }
            catch (ProtocolErrorException error) when (error.Id.HasValue)
            {
                return ([Error(error.Id.Value, "protocol", error.Message)], _trial is null);
            }

            try
            {
                if (request.Op == "describe")
                {
                    return ([Protocol.EncodeOk(request.Id, DescribeResult(), hasResult: true, nodeName: null)], false);
                }

                if (request.Op == "open")
                {
                    return ([await OpenAsync(request).ConfigureAwait(false)], false);
                }

                if (_trial is null)
                {
                    return ([Error(request.Id, "not-open", request.Op + " outside a trial: a trial starts with open")], true);
                }

                return (await HandleTrialAsync(_trial, request).ConfigureAwait(false), false);
            }
            catch (AssertFailureException failure)
            {
                return ([Error(request.Id, "assert", failure.Message, failure.Phase ?? request.Op, failure)], false);
            }
            catch (ProtocolErrorException error)
            {
                return ([Error(request.Id, "protocol", error.Message, request.Op)], false);
            }
            catch (Exception ex) when (IsDefect(ex))
            {
                return ([Error(request.Id, "defect", ex.Message, request.Op)], false);
            }
        }

        private async Task<IReadOnlyList<string>> HandleTrialAsync(ITearTest trial, TearRequest request)
        {
            if (request.Node is not null && !string.Equals(request.Node, _nodeName, StringComparison.Ordinal))
            {
                return [Error(request.Id, "unknown-node", "no node '" + request.Node + "' on this host (it holds '" + _nodeName + "')")];
            }

            if (request.Op != "act" && _roundBatch.Count > 0)
            {
                var got = _roundBatch.Count;
                var expected = _expectedRoundCalls;
                _roundBatch.Clear();
                _expectedRoundCalls = 1;
                var message = $"a round of {expected} acts got only {got} before {request.Op}";
                if (request.Op == "close")
                {
                    _trial = null;
                    _nodeName = null;
                    await trial.DisposeAsync().ConfigureAwait(false);
                }

                return [Error(request.Id, "protocol", message)];
            }

            switch (request.Op)
            {
                case "turn" when request.HasDeliver:
                    return [Error(request.Id, "protocol", "a test host takes no messages")];
                case "evict":
                    return [Error(request.Id, "protocol", "a test host's nodes aren't evicted")];
                case "close":
                    _trial = null;
                    _nodeName = null;
                    _roundBatch.Clear();
                    _expectedRoundCalls = 1;
                    await trial.DisposeAsync().ConfigureAwait(false);
                    return [Ok(request.Id)];
                case "act":
                    return await HandleActAsync(trial, request).ConfigureAwait(false);
            }

            _nowNs = Math.Max(_nowNs, request.NowNs);
            trial.SyncClock(_nowNs);
            switch (request.Op)
            {
                case "choices":
                    return [Ok(request.Id, await trial.ChoicesAsync().ConfigureAwait(false))];
                case "settle":
                    return [Ok(request.Id, await trial.SettleAsync().ConfigureAwait(false))];
                case "check":
                    await trial.CheckAsync().ConfigureAwait(false);
                    return [Ok(request.Id)];
                case "reply":
                case "turn":
                    return [Ok(request.Id)];
                default:
                    return [Error(request.Id, "protocol", "unknown op: " + request.Op)];
            }
        }

        private async Task<IReadOnlyList<string>> HandleActAsync(ITearTest trial, TearRequest request)
        {
            var calls = request.RuntimeCalls;
            var concurrency = trial.MaxConcurrency;
            if (calls > 1 && concurrency < 2)
            {
                return [Error(request.Id, "protocol", "host doesn't support concurrent rounds")];
            }

            if (calls > 1 && calls > concurrency)
            {
                return [Error(request.Id, "protocol", $"a round of {calls} acts exceeds the test's concurrency: {concurrency}")];
            }

            if (calls <= 1 && _roundBatch.Count == 0)
            {
                _nowNs = Math.Max(_nowNs, request.NowNs);
                trial.SyncClock(_nowNs);
                return [Ok(request.Id, await trial.ActAsync(request.Action).ConfigureAwait(false))];
            }

            if (_roundBatch.Count == 0)
            {
                _expectedRoundCalls = (int)calls;
                _roundNowNs = request.NowNs;
            }
            else if (request.NowNs > _roundNowNs)
            {
                _roundNowNs = request.NowNs;
            }

            _roundBatch.Add((request.Id, request.Action));
            if (_roundBatch.Count < _expectedRoundCalls)
            {
                return [];
            }

            var batch = _roundBatch.ToArray();
            var roundNowNs = _roundNowNs;
            _roundBatch.Clear();
            _expectedRoundCalls = 1;

            _nowNs = Math.Max(_nowNs, roundNowNs);
            trial.SyncClock(_nowNs);

            var actions = new JsonElement[batch.Length];
            for (var i = 0; i < batch.Length; i++)
            {
                actions[i] = batch[i].Action;
            }

            try
            {
                var results = await trial.ActRoundAsync(actions).ConfigureAwait(false);
                var frames = new string[batch.Length];
                for (var i = 0; i < batch.Length; i++)
                {
                    frames[i] = Ok(batch[i].Id, i < results.Length ? results[i] : null);
                }

                return frames;
            }
            catch (AssertFailureException failure)
            {
                return BatchErrors(batch, "assert", failure.Message, failure.Phase ?? "act", failure);
            }
            catch (ProtocolErrorException error)
            {
                return BatchErrors(batch, "protocol", error.Message, "act", null);
            }
            catch (Exception ex) when (IsDefect(ex))
            {
                return BatchErrors(batch, "defect", ex.Message, "act", null);
            }
        }

        private string[] BatchErrors(
            (long Id, JsonElement Action)[] batch,
            string kind,
            string message,
            string phase,
            AssertFailureException? failure)
        {
            var frames = new string[batch.Length];
            for (var i = 0; i < batch.Length; i++)
            {
                frames[i] = Error(batch[i].Id, kind, message, phase, failure);
            }

            return frames;
        }

        private static bool IsDefect(Exception ex) =>
            ex is DefectException or InvalidOperationException or ArgumentException or JsonException
                or IOException or UnauthorizedAccessException or OverflowException or FormatException or KeyNotFoundException;

        private async Task<string> OpenAsync(TearRequest request)
        {
            if (_trial is not null)
            {
                return Error(request.Id, "protocol", "the trial is already open");
            }

            if (request.Nodes.Length != 1)
            {
                return Error(request.Id, "unknown-node", "a test host holds one node, but open names " + request.Nodes.Length);
            }

            ITearTest trial;
            switch (request.Test)
            {
                case "live-differ":
                    trial = await LiveTrial.OpenAsync(request).ConfigureAwait(false);
                    break;
                case "replication-convergence":
                    trial = await ReplicationTrial.OpenAsync(request).ConfigureAwait(false);
                    break;
                case "conditional-concurrency":
                    trial = await ConditionalConcurrencyTrial.OpenAsync(request).ConfigureAwait(false);
                    break;
                case "replication-chaos":
                    trial = await ReplicationChaosTrial.OpenAsync(request).ConfigureAwait(false);
                    break;
                case "pinned-binds":
                    trial = await PinnedBindsTrial.OpenAsync(request).ConfigureAwait(false);
                    break;
                case "live-refresh":
                    trial = await LiveRefreshTrial.OpenAsync(request).ConfigureAwait(false);
                    break;
                case "vector-cache":
                    trial = await VectorCacheTrial.OpenAsync(request).ConfigureAwait(false);
                    break;
                case "schema-cache":
                    trial = await SchemaCacheTrial.OpenAsync(request).ConfigureAwait(false);
                    break;
                case "moved-child":
                    trial = await MovedChildTrial.OpenAsync(request).ConfigureAwait(false);
                    break;
                case null:
                    return Error(request.Id, "protocol", "the host serves 9 tests: open must name one with 'test'");
                default:
                    return Error(request.Id, "protocol", "no test named '" + request.Test + "' (this host serves: live-differ, replication-convergence, conditional-concurrency, replication-chaos, pinned-binds, live-refresh, vector-cache, schema-cache, moved-child)");
            }

            try
            {
                trial.SyncClock(request.NowNs);
                await trial.SettleAsync().ConfigureAwait(false);
                await trial.CheckAsync().ConfigureAwait(false);
            }
            catch
            {
                await trial.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            _trial = trial;
            _nodeName = request.Nodes[0];
            _nowNs = request.NowNs;
            _roundBatch.Clear();
            _expectedRoundCalls = 1;
            return Ok(request.Id);
        }

        private string Ok(long id, JsonElement? result = null) =>
            Protocol.EncodeOk(id, result, result.HasValue, _nodeName, _nowNs);

        private string Error(long id, string kind, string message, string? phase = null, AssertFailureException? failure = null) =>
            Protocol.EncodeError(id, kind, message, failure, phase, _nodeName, _nowNs);

        private static JsonElement DescribeResult()
        {
            var tests = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "live-differ",
                    ["description"] = "Live differ equivalence against a real DocumentEngine",
                    ["maxSteps"] = 24,
                    ["concurrency"] = 8,
                    ["bug"] = "planted-bug",
                    ["hosts"] = new JsonArray("app"),
                },
                new JsonObject
                {
                    ["id"] = "replication-convergence",
                    ["description"] = "Two-node replication convergence against real DocumentEngines",
                    ["maxSteps"] = 32,
                    ["bug"] = "planted-bug",
                    ["hosts"] = new JsonArray("app"),
                },
                new JsonObject
                {
                    ["id"] = "conditional-concurrency",
                    ["description"] = "Concurrent conditional writes, deletes, patches, and recreates against a real DocumentEngine",
                    ["maxSteps"] = 24,
                    ["concurrency"] = 8,
                    ["hosts"] = new JsonArray("app"),
                },
                new JsonObject
                {
                    ["id"] = "replication-chaos",
                    ["description"] = "Three-node replication chaos with schema DDL, partitions, out-of-order delivery, and compaction",
                    ["maxSteps"] = 40,
                    ["hosts"] = new JsonArray("app"),
                },
                new JsonObject
                {
                    ["id"] = "pinned-binds",
                    ["description"] = "Writes, search and replication of long texts while the garbage collector keeps moving memory",
                    ["maxSteps"] = 6,
                    ["concurrency"] = 4,
                    ["hosts"] = new JsonArray("app"),
                },
                new JsonObject
                {
                    ["id"] = "live-refresh",
                    ["description"] = "Live queries that a refresh leaves out, compared with a full evaluation on three nodes with changing schemas",
                    ["maxSteps"] = 40,
                    ["hosts"] = new JsonArray("app"),
                },
                new JsonObject
                {
                    ["id"] = "vector-cache",
                    ["description"] = "Vector search from kept vectors, compared with the stored documents while fields come and go, and the limits on what is kept",
                    ["maxSteps"] = 24,
                    ["hosts"] = new JsonArray("app"),
                },
                new JsonObject
                {
                    ["id"] = "schema-cache",
                    ["description"] = "The schema that readers, listeners, live queries and a second node see while fields and relations are added",
                    ["maxSteps"] = 12,
                    ["hosts"] = new JsonArray("app"),
                },
                new JsonObject
                {
                    ["id"] = "moved-child",
                    ["description"] = "A parent deleted on one node while another node moves or edits its children, in every order of arrival",
                    ["maxSteps"] = 36,
                    ["hosts"] = new JsonArray("app"),
                },
            };
            return EngineHelpers.ToElement(new JsonObject { ["tests"] = tests });
        }
    }
}
