using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.AspNetCore.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public sealed record DatastarLiveListCompleted;

public sealed record DatastarLiveListRejected(LiveError Error);

public readonly union DatastarLiveListOutcome(DatastarLiveListCompleted, DatastarLiveListRejected);

public sealed record DatastarLiveListView(
    string ListId,
    Func<string, string> RowId,
    Func<string, string> RowViewId,
    Func<IReadOnlyList<StoredDocument>, IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, object?>> RowsParameters,
    Func<StoredDocument, string?, IReadOnlyDictionary<string, object?>> RowParameters,
    string TotalSignal,
    string StatusSignal,
    string ActiveSignal)
{
    public string IncomingId => DatastarLiveListScript.IncomingId(ListId);
}

public sealed class DatastarLiveList<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TRows,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TRowView>(
    DatastarWriter writer,
    DatastarLiveListView view,
    TimeProvider timeProvider) : IDatastarBatch
    where TRows : IComponent
    where TRowView : IComponent
{
    private readonly List<string> order = [];
    private readonly Dictionary<string, StoredDocument> rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> flashes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> touched = new(StringComparer.Ordinal);
    private readonly DatastarThrottle throttle = new(timeProvider, DatastarThrottle.LiveInterval);
    private List<string> shown = [];
    private Dictionary<string, StoredDocument> shownRows = new(StringComparer.Ordinal);
    private bool synced;
    private int changes;
    private long? total;
    private string? eventId;
    private string status = "Live · subscribed";

    public TimeSpan? Due => throttle.Due;

    public async ValueTask<DatastarLiveListOutcome> RunAsync(LiveQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            await using var stream = query.ChangesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (await DatastarHeartbeat.NextAsync(writer, stream, timeProvider, cancellationToken, this))
            {
                var rejected = await (stream.Current switch
                {
                    LiveReset reset => Reset(reset.Result.Items, reset.Result.Total, DatastarHeartbeat.EventId(reset.Result.Watermark), "Live · subscribed"),
                    LiveDelta delta => Apply(delta),
                    LiveFailed failed => FailedAsync(failed.Error, cancellationToken),
                });
                if (rejected is { } error)
                {
                    return new DatastarLiveListRejected(error);
                }

                if (throttle.IsDue)
                {
                    await FlushAsync(cancellationToken);
                }
            }

            if (throttle.Due is not null)
            {
                await FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DatastarLiveListCompleted();
        }

        return new DatastarLiveListCompleted();
    }

    public async ValueTask ShowAsync(IReadOnlyList<StoredDocument> items, long? count, string label, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        await Reset(items, count, eventId ?? string.Empty, label);
        await FlushAsync(cancellationToken);
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        var id = eventId is { Length: > 0 } mark ? mark : null;
        var staged = order.Where(row => !synced || !shownRows.ContainsKey(row)).Select(row => rows[row]).ToList();
        if (staged.Count > 0)
        {
            await writer.PatchComponentAsync<TRows>(
                view.RowsParameters(staged, touched),
                $"#{view.IncomingId}",
                DatastarPatchMode.Append,
                id,
                cancellationToken);
        }

        if (synced)
        {
            foreach (var row in order)
            {
                if (shownRows.TryGetValue(row, out var before) && (!ReferenceEquals(before, rows[row]) || touched.ContainsKey(row)))
                {
                    await writer.PatchComponentAsync<TRowView>(
                        view.RowParameters(rows[row], FlashOf(row)),
                        $"#{view.RowViewId(row)}",
                        DatastarPatchMode.Replace,
                        id,
                        cancellationToken);
                }
            }
        }

        if (!synced || staged.Count > 0 || !shown.SequenceEqual(order, StringComparer.Ordinal))
        {
            await writer.ExecuteScriptAsync(DatastarLiveListScript.Sync(view.ListId, order.Select(view.RowId), !synced), autoRemove: true, cancellationToken);
        }

        var stamp = timeProvider.GetUtcNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var label = changes == 0 ? status : $"Live · {Describe(changes)} at {stamp}";
        await SignalsAsync(total, label, id, true, cancellationToken);
        shown = [.. order];
        shownRows = new Dictionary<string, StoredDocument>(rows, StringComparer.Ordinal);
        touched.Clear();
        synced = true;
        changes = 0;
        throttle.Flushed();
    }

    private ValueTask<LiveError?> Reset(IReadOnlyList<StoredDocument> items, long? count, string mark, string label)
    {
        order.Clear();
        rows.Clear();
        flashes.Clear();
        touched.Clear();
        foreach (var row in items)
        {
            order.Add(row.Id);
            rows[row.Id] = row;
        }

        changes = 0;
        total = count;
        eventId = mark;
        status = label;
        throttle.Mark();
        return ValueTask.FromResult<LiveError?>(null);
    }

    private ValueTask<LiveError?> Apply(LiveDelta delta)
    {
        foreach (var op in delta.Ops)
        {
            var applied = op switch
            {
                RowInserted inserted => Insert(inserted.Id, inserted.AfterId, inserted.Row),
                RowUpdated updated => Update(updated.Id, updated.Row),
                RowRemoved removed => Remove(removed.Id),
                RowMoved moved => Move(moved.Id, moved.AfterId),
            };
            changes += applied ? 1 : 0;
        }

        total = delta.Total ?? total;
        eventId = DatastarHeartbeat.EventId(delta.Watermark);
        throttle.Mark();
        return ValueTask.FromResult<LiveError?>(null);
    }

    private async ValueTask<LiveError?> FailedAsync(LiveError error, CancellationToken cancellationToken)
    {
        if (!error.Retryable)
        {
            return error;
        }

        await SignalsAsync(null, $"Reconnecting · {error.Message}", null, false, cancellationToken);
        return null;
    }

    private bool Insert(string id, string? afterId, StoredDocument row)
    {
        order.Remove(id);
        order.Insert(Position(afterId), id);
        rows[id] = row;
        Touch(id);
        return true;
    }

    private bool Update(string id, StoredDocument row)
    {
        if (!rows.ContainsKey(id))
        {
            order.Add(id);
        }

        rows[id] = row;
        Touch(id);
        return true;
    }

    private bool Remove(string id)
    {
        flashes.Remove(id);
        touched.Remove(id);
        return order.Remove(id) | rows.Remove(id);
    }

    private bool Move(string id, string? afterId)
    {
        if (!order.Remove(id))
        {
            return false;
        }

        order.Insert(Position(afterId), id);
        Touch(id);
        return true;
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

    private void Touch(string id)
    {
        var next = flashes.TryGetValue(id, out var count) ? count + 1 : 0;
        flashes[id] = next;
        touched[id] = next % 2 == 0 ? "a" : "b";
    }

    private string? FlashOf(string row) => touched.TryGetValue(row, out var flash) ? flash : null;

    private ValueTask SignalsAsync(long? count, string label, string? id, bool active, CancellationToken cancellationToken)
    {
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal) { [view.StatusSignal] = label, [view.ActiveSignal] = active };
        if (count is { } value)
        {
            signals[view.TotalSignal] = value;
        }

        return writer.PatchSignalsAsync(DashboardResponses.Signals(signals), false, id, cancellationToken);
    }

    private static string Describe(int ops) => ops == 1 ? "1 change" : $"{ops.ToString(CultureInfo.InvariantCulture)} changes";
}

public interface IDatastarBatch
{
    TimeSpan? Due { get; }

    ValueTask FlushAsync(CancellationToken cancellationToken);
}

public sealed class DatastarThrottle(TimeProvider timeProvider, TimeSpan interval)
{
    public static readonly TimeSpan LiveInterval = TimeSpan.FromMilliseconds(500);

    private long flushedAt;
    private bool pending;

    public bool IsDue => pending && (flushedAt == 0 || timeProvider.GetElapsedTime(flushedAt) >= interval);

    public TimeSpan? Due => !pending ? null
        : flushedAt == 0 ? TimeSpan.Zero
        : timeProvider.GetElapsedTime(flushedAt) is var elapsed && elapsed >= interval ? TimeSpan.Zero : interval - elapsed;

    public void Mark() => pending = true;

    public void Flushed()
    {
        pending = false;
        flushedAt = timeProvider.GetTimestamp();
    }
}

public static class DatastarHeartbeat
{
    public static string EventId(LiveWatermark? watermark) =>
        watermark is { } mark ? string.Create(CultureInfo.InvariantCulture, $"{mark.Epoch}:{mark.Node}:{mark.Seq}") : string.Empty;

    public static async ValueTask<bool> NextAsync<T>(
        DatastarWriter writer,
        IAsyncEnumerator<T> changes,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        IDatastarBatch? batch = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(changes);
        var next = changes.MoveNextAsync().AsTask();
        while (true)
        {
            var due = batch?.Due;
            using var beat = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(due ?? DashboardLiveFeed.Heartbeat, timeProvider, beat.Token);
            var finished = await Task.WhenAny(next, delay);
            if (finished == next || cancellationToken.IsCancellationRequested)
            {
                await beat.CancelAsync();
                return await next;
            }

            try
            {
                if (due is not null && batch is not null)
                {
                    await batch.FlushAsync(cancellationToken);
                }
                else
                {
                    await writer.HeartbeatAsync(cancellationToken);
                }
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
