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
        private ulong _nowNs;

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

                    var (frame, stop) = await HandleLineAsync(line).ConfigureAwait(false);
                    await channel.WriteFrameAsync(frame, cancellationToken).ConfigureAwait(false);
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

        private async Task<(string Frame, bool Stop)> HandleLineAsync(string line)
        {
            TearRequest request;
            try
            {
                request = Protocol.Decode(line);
            }
            catch (ProtocolErrorException error) when (error.Id.HasValue)
            {
                return (Error(error.Id.Value, "protocol", error.Message), _trial is null);
            }

            try
            {
                if (request.Op == "describe")
                {
                    return (Protocol.EncodeOk(request.Id, DescribeResult(), hasResult: true, nodeName: null), false);
                }

                if (request.Op == "open")
                {
                    return (await OpenAsync(request).ConfigureAwait(false), false);
                }

                if (_trial is null)
                {
                    return (Error(request.Id, "not-open", request.Op + " outside a trial: a trial starts with open"), true);
                }

                return (await HandleTrialAsync(_trial, request).ConfigureAwait(false), false);
            }
            catch (AssertFailureException failure)
            {
                return (Error(request.Id, "assert", failure.Message, failure.Phase ?? request.Op, failure), false);
            }
            catch (ProtocolErrorException error)
            {
                return (Error(request.Id, "protocol", error.Message, request.Op), false);
            }
            catch (Exception ex) when (ex is DefectException or InvalidOperationException or ArgumentException or JsonException
                or IOException or UnauthorizedAccessException or OverflowException or FormatException or KeyNotFoundException)
            {
                return (Error(request.Id, "defect", ex.Message, request.Op), false);
            }
        }

        private async Task<string> HandleTrialAsync(ITearTest trial, TearRequest request)
        {
            if (request.Node is not null && !string.Equals(request.Node, _nodeName, StringComparison.Ordinal))
            {
                return Error(request.Id, "unknown-node", "no node '" + request.Node + "' on this host (it holds '" + _nodeName + "')");
            }

            switch (request.Op)
            {
                case "act" when request.RuntimeCalls > 1:
                    return Error(request.Id, "protocol", "host doesn't support concurrent rounds");
                case "turn" when request.HasDeliver:
                    return Error(request.Id, "protocol", "a test host takes no messages");
                case "evict":
                    return Error(request.Id, "protocol", "a test host's nodes aren't evicted");
                case "close":
                    _trial = null;
                    _nodeName = null;
                    await trial.DisposeAsync().ConfigureAwait(false);
                    return Ok(request.Id);
            }

            _nowNs = Math.Max(_nowNs, request.NowNs);
            trial.SyncClock(_nowNs);
            switch (request.Op)
            {
                case "choices":
                    return Ok(request.Id, await trial.ChoicesAsync().ConfigureAwait(false));
                case "act":
                    return Ok(request.Id, await trial.ActAsync(request.Action).ConfigureAwait(false));
                case "settle":
                    return Ok(request.Id, await trial.SettleAsync().ConfigureAwait(false));
                case "check":
                    await trial.CheckAsync().ConfigureAwait(false);
                    return Ok(request.Id);
                case "reply":
                case "turn":
                    return Ok(request.Id);
                default:
                    return Error(request.Id, "protocol", "unknown op: " + request.Op);
            }
        }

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
                case null:
                    return Error(request.Id, "protocol", "the host serves 2 tests: open must name one with 'test'");
                default:
                    return Error(request.Id, "protocol", "no test named '" + request.Test + "' (this host serves: live-differ, replication-convergence)");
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
