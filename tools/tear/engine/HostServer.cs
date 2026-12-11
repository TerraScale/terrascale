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
        private ITearTest? _trial;
        private string? _nodeName;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    var line = await channel.ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    if (await HandleLineAsync(line, cancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }
                }
            }
            finally
            {
                if (_trial is not null)
                {
                    try
                    {
                        await _trial.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                    {
                    }

                    _trial = null;
                }
            }
        }

        private async Task<bool> HandleLineAsync(string line, CancellationToken cancellationToken)
        {
            TearRequest request;
            try
            {
                request = Protocol.Decode(line);
            }
            catch (ProtocolErrorException error)
            {
                if (error.Id is not long errorId)
                {
                    throw new InvalidOperationException(error.Message);
                }

                await WriteErrorAsync(errorId, "protocol", error.Message, null, null, cancellationToken).ConfigureAwait(false);
                return _trial is null;
            }

            try
            {
                return await HandleRequestAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (AssertFailureException failure)
            {
                failure.Phase ??= PhaseOf(request.Op);
                await WriteErrorAsync(request.Id, "assert", failure.Message, failure, failure.Phase, cancellationToken).ConfigureAwait(false);
                return false;
            }
            catch (DefectException defect)
            {
                await WriteErrorAsync(request.Id, "defect", defect.Message, null, PhaseOf(request.Op), cancellationToken).ConfigureAwait(false);
                return false;
            }
            catch (ProtocolErrorException error)
            {
                await WriteErrorAsync(request.Id, "protocol", error.Message, null, PhaseOf(request.Op), cancellationToken).ConfigureAwait(false);
                return false;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException or IOException or UnauthorizedAccessException or OverflowException or FormatException)
            {
                await WriteErrorAsync(request.Id, "defect", ex.Message, null, PhaseOf(request.Op), cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        private async Task<bool> HandleRequestAsync(TearRequest request, CancellationToken cancellationToken)
        {
            switch (request.Op)
            {
                case "describe":
                    await WriteOkAsync(request.Id, DescribeResult(), hasResult: true, nodeName: null, cancellationToken).ConfigureAwait(false);
                    return false;
                case "open":
                    return await OpenAsync(request, cancellationToken).ConfigureAwait(false);
            }

            if (_trial is null)
            {
                await WriteErrorAsync(request.Id, "not-open", request.Op + " outside a trial: a trial starts with open", null, null, cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (request.Node is not null && _nodeName is not null
                && !string.Equals(request.Node, _nodeName, StringComparison.Ordinal))
            {
                await WriteErrorAsync(request.Id, "unknown-node", "no node '" + request.Node + "' on this host (it holds '" + _nodeName + "')", null, null, cancellationToken).ConfigureAwait(false);
                return false;
            }

            switch (request.Op)
            {
                case "choices":
                {
                    _trial.SyncClock(request.NowNs);
                    var choices = await _trial.ChoicesAsync().ConfigureAwait(false);
                    await WriteOkAsync(request.Id, choices, hasResult: true, _nodeName, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                case "act":
                {
                    _trial.SyncClock(request.NowNs);
                    var result = await _trial.ActAsync(request.Action).ConfigureAwait(false);
                    await WriteOkAsync(request.Id, result, hasResult: true, _nodeName, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                case "settle":
                {
                    _trial.SyncClock(request.NowNs);
                    var observed = await _trial.SettleAsync().ConfigureAwait(false);
                    await WriteOkAsync(request.Id, observed, hasResult: true, _nodeName, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                case "check":
                {
                    _trial.SyncClock(request.NowNs);
                    await _trial.CheckAsync().ConfigureAwait(false);
                    await WriteOkAsync(request.Id, null, hasResult: false, _nodeName, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                case "reply":
                {
                    _trial.SyncClock(request.NowNs);
                    await WriteOkAsync(request.Id, null, hasResult: false, _nodeName, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                case "turn":
                {
                    if (request.HasDeliver)
                    {
                        await WriteErrorAsync(request.Id, "protocol", "a test host takes no messages", null, "turn", cancellationToken).ConfigureAwait(false);
                        return false;
                    }

                    _trial.SyncClock(request.NowNs);
                    await WriteOkAsync(request.Id, null, hasResult: false, _nodeName, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                case "evict":
                    await WriteErrorAsync(request.Id, "protocol", "a test host's nodes aren't evicted", null, "evict", cancellationToken).ConfigureAwait(false);
                    return false;
                case "close":
                    return await CloseAsync(request, cancellationToken).ConfigureAwait(false);
                default:
                    await WriteErrorAsync(request.Id, "protocol", "unknown op: " + request.Op, null, PhaseOf(request.Op), cancellationToken).ConfigureAwait(false);
                    return false;
            }
        }

        private async Task<bool> OpenAsync(TearRequest request, CancellationToken cancellationToken)
        {
            if (_trial is not null)
            {
                await WriteErrorAsync(request.Id, "protocol", "the trial is already open", null, "open", cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (request.Nodes.Length != 1)
            {
                await WriteErrorAsync(request.Id, "unknown-node", "a test host holds one node, but open names " + request.Nodes.Length, null, "open", cancellationToken).ConfigureAwait(false);
                return false;
            }

            var testId = request.Test;
            if (testId is null)
            {
                await WriteErrorAsync(request.Id, "protocol", "the host serves 2 tests: open must name one with 'test'", null, "open", cancellationToken).ConfigureAwait(false);
                return false;
            }

            ITearTest trial;
            try
            {
                ITearTest created = testId switch
                {
                    "live-differ" => await LiveTrial.OpenAsync(request).ConfigureAwait(false),
                    "replication-convergence" => await ReplicationTrial.OpenAsync(request).ConfigureAwait(false),
                    _ => throw new ProtocolErrorException("no test named '" + testId + "' (this host serves: live-differ, replication-convergence)", request.Id),
                };
                trial = created;
            }
            catch (ProtocolErrorException error)
            {
                await WriteErrorAsync(request.Id, "protocol", error.Message, null, "open", cancellationToken).ConfigureAwait(false);
                return false;
            }

            _trial = trial;
            _nodeName = request.Nodes[0];
            _trial.SyncClock(request.NowNs);
            await WriteOkAsync(request.Id, null, hasResult: false, _nodeName, cancellationToken).ConfigureAwait(false);
            return false;
        }

        private async Task<bool> CloseAsync(TearRequest request, CancellationToken cancellationToken)
        {
            if (_trial is null)
            {
                await WriteOkAsync(request.Id, null, hasResult: false, nodeName: null, cancellationToken).ConfigureAwait(false);
                return false;
            }

            var trial = _trial;
            _trial = null;
            _nodeName = null;
            await trial.DisposeAsync().ConfigureAwait(false);
            await WriteOkAsync(request.Id, null, hasResult: false, nodeName: null, cancellationToken).ConfigureAwait(false);
            return false;
        }

        private async Task WriteOkAsync(long id, JsonElement? result, bool hasResult, string? nodeName, CancellationToken cancellationToken)
        {
            var frame = Protocol.EncodeOk(id, result, hasResult, nodeName);
            await channel.WriteFrameAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        private Task WriteErrorAsync(long id, string kind, string message, AssertFailureException? failure, string? phase, CancellationToken cancellationToken = default) =>
            WriteErrorAsync(id, kind, message, failure, phase, _nodeName, cancellationToken);

        private async Task WriteErrorAsync(long id, string kind, string message, AssertFailureException? failure, string? phase, string? nodeName, CancellationToken cancellationToken)
        {
            var frame = Protocol.EncodeError(id, kind, message, failure, phase, nodeName);
            await channel.WriteFrameAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        private static string PhaseOf(string op) => op;

        private static JsonElement DescribeResult()
        {
            var tests = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "live-differ",
                    ["description"] = "Live differ equivalence against a real DocumentEngine",
                    ["maxSteps"] = 24,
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
            };
            return EngineHelpers.ToElement(new JsonObject { ["tests"] = tests });
        }
    }
}
