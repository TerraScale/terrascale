using TerraScale.Sdk;

namespace TerraScaleBench;

public sealed partial class E2eSuite
{
    private const string StaleEventId = "other-node:0:5:5";

    private static string Describe(ChangeStreamEvent<Item> item) => item switch
    {
        CollectionChangeEvent<Item> change => change.EventType,
        ChangeResync resync => $"resync:{resync.Reason}",
    };

    private static string Describe(SubscriptionEnd? end) => end switch
    {
        SubscriptionClosed closed => closed.Reason,
        ApiFailure failure => failure.Code,
        null => "open",
    };

    private static string Status(CountDocumentsOutcome outcome) => outcome switch
    {
        long => "ok",
        ApiFailure failure => $"{failure.StatusCode} {failure.Code}",
    };

    private async Task<string?> ResyncAndRefreshAsync()
    {
        using var cts = new CancellationTokenSource(LiveTimeout);
        var subscription = Ok.Subscribed(await Items.SubscribeAsync(new SubscribeOptions { LastEventId = StaleEventId }, cts.Token), "subscribe stale");
        string resynced;
        await using (subscription)
        {
            await using var stream = subscription.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token);
            Ok.Check(await stream.MoveNextAsync(), "stream ended before the resync signal");
            resynced = Describe(stream.Current);
            Ok.Check(resynced.StartsWith("resync:", StringComparison.Ordinal), $"expected a resync signal, got {resynced}");
            Ok.Doc(await Items.InsertAsync(new Item("after resync", "realtime", 1), cts.Token), "insert after resync");
            Ok.Check(await stream.MoveNextAsync() && Describe(stream.Current) == ChangeEventTypes.Insert, "no insert event after the resync");
        }

        var terminal = Ok.Subscribed(
            await Items.SubscribeAsync(new SubscribeOptions { LastEventId = StaleEventId, ResyncOnOverflow = false }, cts.Token),
            "subscribe stale without resync");
        await using (terminal)
        {
            await foreach (var _ in terminal.ReadAllAsync(cts.Token))
            {
            }
            Ok.Check(Describe(terminal.End) == SubscriptionCloseReasons.Overflow, $"opt-out ended with {Describe(terminal.End)}");
        }

        var refreshes = 0;
        using var refreshing = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = new Uri(env.Url),
            TokenProvider = (request, _) =>
            {
                if (request.Refresh)
                {
                    Interlocked.Increment(ref refreshes);
                }
                return ValueTask.FromResult<string?>(request.Refresh ? env.ApiKey : "tsk_expired");
            },
        });
        var counted = Status(await refreshing.Database(env.ProjectId, env.Database).Collection<Item>().CountAsync(cancellationToken: cts.Token));
        Ok.Check(counted == "ok" && refreshes == 1, $"refresh replay returned {counted} after {refreshes} refreshes");

        var rejected = 0;
        using var revoked = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = new Uri(env.Url),
            TokenProvider = (request, _) =>
            {
                rejected += request.Refresh ? 1 : 0;
                return ValueTask.FromResult<string?>(request.Refresh ? "tsk_revoked" : "tsk_expired");
            },
        });
        var denied = Status(await revoked.Database(env.ProjectId, env.Database).Collection<Item>().CountAsync(cancellationToken: cts.Token));
        Ok.Check(denied.StartsWith("401 ", StringComparison.Ordinal) && rejected == 1, $"rejected refresh returned {denied} after {rejected} refreshes");
        return $"{resynced}, 1 refresh";
    }
}
