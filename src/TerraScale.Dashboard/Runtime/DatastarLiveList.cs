using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.AspNetCore.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public sealed record DatastarLiveListCompleted;

public sealed record DatastarLiveListRejected(LiveError Error);

public readonly union DatastarLiveListOutcome(DatastarLiveListCompleted, DatastarLiveListRejected);

public sealed record DatastarLiveListView(
    string ListSelector,
    Func<string, string> RowSelector,
    Func<IReadOnlyList<StoredDocument>, IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, object?>> ListParameters,
    Func<StoredDocument, string?, IReadOnlyDictionary<string, object?>> RowParameters,
    string TotalSignal,
    string StatusSignal);

public sealed class DatastarLiveList<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TList,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TRow>(
    DatastarWriter writer,
    DatastarLiveListView view,
    TimeProvider timeProvider)
    where TList : IComponent
    where TRow : IComponent
{
    private readonly List<string> order = [];
    private readonly Dictionary<string, StoredDocument> rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> flashes = new(StringComparer.Ordinal);

    public async ValueTask<DatastarLiveListOutcome> RunAsync(LiveQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            await using var changes = query.ChangesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (await DatastarHeartbeat.NextAsync(writer, changes, timeProvider, cancellationToken))
            {
                var rejected = await (changes.Current switch
                {
                    LiveReset reset => ResetAsync(reset.Result, cancellationToken),
                    LiveDelta delta => DeltaAsync(delta, cancellationToken),
                    LiveFailed failed => FailedAsync(failed.Error, cancellationToken),
                });
                if (rejected is { } error)
                {
                    return new DatastarLiveListRejected(error);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DatastarLiveListCompleted();
        }

        return new DatastarLiveListCompleted();
    }

    private async ValueTask<LiveError?> ResetAsync(LiveResult result, CancellationToken cancellationToken)
    {
        order.Clear();
        rows.Clear();
        flashes.Clear();
        foreach (var row in result.Items)
        {
            order.Add(row.Id);
            rows[row.Id] = row;
        }

        var eventId = DatastarHeartbeat.EventId(result.Watermark);
        await ListAsync(new Dictionary<string, string>(StringComparer.Ordinal), eventId, cancellationToken);
        await SignalsAsync(result.Total, "Live · subscribed", eventId, cancellationToken);
        return null;
    }

    private async ValueTask<LiveError?> DeltaAsync(LiveDelta delta, CancellationToken cancellationToken)
    {
        var before = order.Count;
        var relist = false;
        var touched = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var op in delta.Ops)
        {
            relist |= op switch
            {
                RowInserted inserted => Insert(inserted.Id, inserted.AfterId, inserted.Row, touched),
                RowUpdated updated => Update(updated.Id, updated.Row, touched),
                RowRemoved removed => Remove(removed.Id, touched),
                RowMoved moved => Move(moved.Id, moved.AfterId, touched),
            };
        }

        var eventId = DatastarHeartbeat.EventId(delta.Watermark);
        if (relist || (before > 0) != (order.Count > 0))
        {
            await ListAsync(touched, eventId, cancellationToken);
        }
        else
        {
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var op in delta.Ops)
            {
                await (op switch
                {
                    RowInserted inserted => MoveRowAsync(inserted.Id, inserted.AfterId, touched, emitted, eventId, cancellationToken),
                    RowUpdated updated => emitted.Contains(updated.Id) ? ValueTask.CompletedTask : RowAsync(updated.Id, touched, eventId, cancellationToken),
                    RowRemoved removed => writer.RemoveElementsAsync(view.RowSelector(removed.Id), Id(eventId), cancellationToken),
                    RowMoved moved => MoveRowAsync(moved.Id, moved.AfterId, touched, emitted, eventId, cancellationToken),
                });
            }
        }

        var stamp = timeProvider.GetUtcNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        await SignalsAsync(delta.Total, $"Live · {Describe(delta.Ops.Count)} at {stamp}", eventId, cancellationToken);
        return null;
    }

    private async ValueTask<LiveError?> FailedAsync(LiveError error, CancellationToken cancellationToken)
    {
        if (!error.Retryable)
        {
            return error;
        }

        await SignalsAsync(null, $"Reconnecting · {error.Message}", null, cancellationToken);
        return null;
    }

    private bool Insert(string id, string? afterId, StoredDocument row, Dictionary<string, string> touched)
    {
        var existed = order.Remove(id);
        var missingAnchor = afterId is not null && !order.Contains(afterId);
        order.Insert(Position(afterId), id);
        rows[id] = row;
        Touch(id, touched);
        return existed || missingAnchor;
    }

    private bool Update(string id, StoredDocument row, Dictionary<string, string> touched)
    {
        var known = rows.ContainsKey(id);
        rows[id] = row;
        if (!known)
        {
            order.Add(id);
        }

        Touch(id, touched);
        return !known;
    }

    private bool Remove(string id, Dictionary<string, string> touched)
    {
        order.Remove(id);
        rows.Remove(id);
        flashes.Remove(id);
        touched.Remove(id);
        return false;
    }

    private bool Move(string id, string? afterId, Dictionary<string, string> touched)
    {
        if (!order.Remove(id))
        {
            return true;
        }

        var missingAnchor = afterId is not null && !order.Contains(afterId);
        order.Insert(Position(afterId), id);
        Touch(id, touched);
        return missingAnchor;
    }

    private int Position(string? afterId)
    {
        if (afterId is null)
        {
            return 0;
        }

        var index = order.IndexOf(afterId);
        return index < 0 ? order.Count : index + 1;
    }

    private void Touch(string id, Dictionary<string, string> touched)
    {
        var next = flashes.TryGetValue(id, out var count) ? count + 1 : 0;
        flashes[id] = next;
        touched[id] = next % 2 == 0 ? "a" : "b";
    }

    private ValueTask ListAsync(IReadOnlyDictionary<string, string> touched, string eventId, CancellationToken cancellationToken)
    {
        var items = new List<StoredDocument>(order.Count);
        foreach (var id in order)
        {
            if (rows.TryGetValue(id, out var row))
            {
                items.Add(row);
            }
        }

        return writer.PatchComponentAsync<TList>(
            view.ListParameters(items, touched),
            view.ListSelector,
            DatastarPatchMode.Outer,
            Id(eventId),
            cancellationToken);
    }

    private ValueTask PlaceRowAsync(
        string id,
        string? afterId,
        Dictionary<string, string> touched,
        HashSet<string> emitted,
        string eventId,
        CancellationToken cancellationToken)
    {
        if (!rows.TryGetValue(id, out var row))
        {
            return ValueTask.CompletedTask;
        }

        emitted.Add(id);
        var selector = afterId is { } anchor ? view.RowSelector(anchor) : view.ListSelector;
        var mode = afterId is not null ? DatastarPatchMode.After : DatastarPatchMode.Prepend;
        return writer.PatchComponentAsync<TRow>(
            view.RowParameters(row, touched.TryGetValue(id, out var flash) ? flash : null),
            selector,
            mode,
            Id(eventId),
            cancellationToken);
    }

    private async ValueTask MoveRowAsync(
        string id,
        string? afterId,
        Dictionary<string, string> touched,
        HashSet<string> emitted,
        string eventId,
        CancellationToken cancellationToken)
    {
        await writer.RemoveElementsAsync(view.RowSelector(id), Id(eventId), cancellationToken);
        await PlaceRowAsync(id, afterId, touched, emitted, eventId, cancellationToken);
    }

    private ValueTask RowAsync(string id, Dictionary<string, string> touched, string eventId, CancellationToken cancellationToken) =>
        rows.TryGetValue(id, out var row)
            ? writer.PatchComponentAsync<TRow>(
                view.RowParameters(row, touched.TryGetValue(id, out var flash) ? flash : null),
                view.RowSelector(id),
                DatastarPatchMode.Outer,
                Id(eventId),
                cancellationToken)
            : ValueTask.CompletedTask;

    private ValueTask SignalsAsync(long? total, string status, string? eventId, CancellationToken cancellationToken)
    {
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal) { [view.StatusSignal] = status };
        if (total is { } count)
        {
            signals[view.TotalSignal] = count;
        }

        return writer.PatchSignalsAsync(DashboardResponses.Signals(signals), false, Id(eventId), cancellationToken);
    }

    private static string? Id(string? eventId) => eventId is { Length: > 0 } ? eventId : null;

    private static string Describe(int ops) => ops == 1 ? "1 change" : $"{ops.ToString(CultureInfo.InvariantCulture)} changes";
}

public static class DatastarHeartbeat
{
    public static string EventId(LiveWatermark? watermark) =>
        watermark is { } mark ? string.Create(CultureInfo.InvariantCulture, $"{mark.Epoch}:{mark.Node}:{mark.Seq}") : string.Empty;

    public static async ValueTask<bool> NextAsync<T>(
        DatastarWriter writer,
        IAsyncEnumerator<T> changes,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(changes);
        var next = changes.MoveNextAsync().AsTask();
        while (true)
        {
            using var beat = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(DashboardLiveFeed.Heartbeat, timeProvider, beat.Token);
            var finished = await Task.WhenAny(next, delay);
            if (finished == next || cancellationToken.IsCancellationRequested)
            {
                await beat.CancelAsync();
                return await next;
            }

            try
            {
                await writer.HeartbeatAsync(cancellationToken);
            }
            catch
            {
                await beat.CancelAsync();
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
        }
    }
}
