using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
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
    Func<IReadOnlyList<StoredDocument>, IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, object?>> ListParameters,
    Func<StoredDocument, string?, IReadOnlyDictionary<string, object?>> RowParameters,
    string TotalSignal,
    string StatusSignal);

public sealed class DatastarLiveList<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TList,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TRow,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TRowView>(
    DatastarWriter writer,
    DatastarLiveListView view,
    TimeProvider timeProvider) : IDatastarBatch
    where TList : IComponent
    where TRow : IComponent
    where TRowView : IComponent
{
    private readonly List<string> order = [];
    private readonly Dictionary<string, StoredDocument> rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> flashes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> touched = new(StringComparer.Ordinal);
    private readonly DatastarThrottle throttle = new(timeProvider, DatastarThrottle.LiveInterval);
    private List<string> shown = [];
    private Dictionary<string, StoredDocument> shownRows = new(StringComparer.Ordinal);
    private bool relist;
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
                    LiveReset reset => Reset(reset.Result),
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

    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        var id = eventId is { Length: > 0 } mark ? mark : null;
        if (relist || (shown.Count > 0) != (order.Count > 0))
        {
            await ListAsync(id, cancellationToken);
        }
        else
        {
            await DiffAsync(id, cancellationToken);
        }

        var stamp = timeProvider.GetUtcNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var label = changes == 0 ? status : $"Live · {Describe(changes)} at {stamp}";
        await SignalsAsync(total, label, id, cancellationToken);
        shown = [.. order];
        shownRows = new Dictionary<string, StoredDocument>(rows, StringComparer.Ordinal);
        touched.Clear();
        relist = false;
        changes = 0;
        throttle.Flushed();
    }

    private ValueTask<LiveError?> Reset(LiveResult result)
    {
        order.Clear();
        rows.Clear();
        flashes.Clear();
        touched.Clear();
        foreach (var row in result.Items)
        {
            order.Add(row.Id);
            rows[row.Id] = row;
        }

        relist |= shown.Count == 0;
        changes = 0;
        total = result.Total;
        eventId = DatastarHeartbeat.EventId(result.Watermark);
        status = "Live · subscribed";
        throttle.Mark();
        return ValueTask.FromResult<LiveError?>(null);
    }

    private ValueTask<LiveError?> Apply(LiveDelta delta)
    {
        foreach (var op in delta.Ops)
        {
            relist |= op switch
            {
                RowInserted inserted => Insert(inserted.Id, inserted.AfterId, inserted.Row),
                RowUpdated updated => Update(updated.Id, updated.Row),
                RowRemoved removed => Remove(removed.Id),
                RowMoved moved => Move(moved.Id, moved.AfterId),
            };
        }

        changes += delta.Ops.Count;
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

        await SignalsAsync(null, $"Reconnecting · {error.Message}", null, cancellationToken);
        return null;
    }

    private bool Insert(string id, string? afterId, StoredDocument row)
    {
        order.Remove(id);
        var missingAnchor = afterId is not null && !order.Contains(afterId);
        order.Insert(Position(afterId), id);
        rows[id] = row;
        Touch(id);
        return missingAnchor;
    }

    private bool Update(string id, StoredDocument row)
    {
        var known = rows.ContainsKey(id);
        rows[id] = row;
        if (!known)
        {
            order.Add(id);
        }

        Touch(id);
        return !known;
    }

    private bool Remove(string id)
    {
        order.Remove(id);
        rows.Remove(id);
        flashes.Remove(id);
        touched.Remove(id);
        return false;
    }

    private bool Move(string id, string? afterId)
    {
        if (!order.Remove(id))
        {
            return true;
        }

        var missingAnchor = afterId is not null && !order.Contains(afterId);
        order.Insert(Position(afterId), id);
        Touch(id);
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

    private void Touch(string id)
    {
        var next = flashes.TryGetValue(id, out var count) ? count + 1 : 0;
        flashes[id] = next;
        touched[id] = next % 2 == 0 ? "a" : "b";
    }

    private ValueTask ListAsync(string? id, CancellationToken cancellationToken)
    {
        var items = new List<StoredDocument>(order.Count);
        foreach (var row in order)
        {
            if (rows.TryGetValue(row, out var document))
            {
                items.Add(document);
            }
        }

        return writer.PatchComponentAsync<TList>(
            view.ListParameters(items, touched),
            $"#{view.ListId}",
            DatastarPatchMode.Replace,
            id,
            cancellationToken);
    }

    private async ValueTask DiffAsync(string? id, CancellationToken cancellationToken)
    {
        var removed = shown.Where(row => !rows.ContainsKey(row)).ToArray();
        if (removed.Length > 0)
        {
            await writer.RemoveElementsAsync(string.Join(", ", removed.Select(row => $"#{view.RowId(row)}")), id, cancellationToken);
        }

        var placed = shown.Where(rows.ContainsKey).ToList();
        var target = order.Where(shownRows.ContainsKey).ToArray();
        var moves = new List<string?[]>();
        for (var i = 0; i < target.Length; i++)
        {
            if (!string.Equals(placed[i], target[i], StringComparison.Ordinal))
            {
                placed.Remove(target[i]);
                placed.Insert(i, target[i]);
                moves.Add([view.RowId(target[i]), i > 0 ? view.RowId(target[i - 1]) : null]);
            }
        }

        if (moves.Count > 0)
        {
            await writer.ExecuteScriptAsync(MoveScript(moves), autoRemove: true, cancellationToken);
        }

        for (var i = 0; i < order.Count; i++)
        {
            var row = order[i];
            if (!shownRows.TryGetValue(row, out var before))
            {
                await PlaceRowAsync(row, i > 0 ? order[i - 1] : null, id, cancellationToken);
            }
            else if (!ReferenceEquals(before, rows[row]) || touched.ContainsKey(row))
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

    private ValueTask PlaceRowAsync(string row, string? afterId, string? id, CancellationToken cancellationToken) =>
        writer.PatchComponentAsync<TRow>(
            view.RowParameters(rows[row], FlashOf(row)),
            afterId is { } anchor ? $"#{view.RowId(anchor)}" : $"#{view.ListId}",
            afterId is not null ? DatastarPatchMode.After : DatastarPatchMode.Prepend,
            id,
            cancellationToken);

    private string? FlashOf(string row) => touched.TryGetValue(row, out var flash) ? flash : null;

    private string MoveScript(List<string?[]> moves) =>
        $"(() => {{ const list = document.getElementById({DashboardJson.JsString(view.ListId)}); if (!list) {{ return; }} "
        + $"for (const [rowId, afterId] of {JsonSerializer.Serialize(moves, DashboardJson.Options)}) {{ const row = document.getElementById(rowId); if (!row) {{ continue; }} "
        + "const anchor = afterId && document.getElementById(afterId); anchor ? anchor.after(row) : list.prepend(row); } })()";

    private ValueTask SignalsAsync(long? count, string label, string? id, CancellationToken cancellationToken)
    {
        var signals = new Dictionary<string, object?>(StringComparer.Ordinal) { [view.StatusSignal] = label };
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
