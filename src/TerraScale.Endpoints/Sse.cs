using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.IO.Pipelines;
using Microsoft.Extensions.Hosting;

namespace TerraScale.Endpoints;

public static class Sse
{
    public static IResult Stream(Func<SseClient, CancellationToken, Task> handler, bool cancelOnShutdown = true)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new SseResult(handler, cancelOnShutdown);
    }
}

public sealed class SseClient : IDisposable
{
    internal static readonly TimeSpan DefaultRetry = TimeSpan.FromSeconds(1);

    private const int MaxRetainedBufferChars = 64 * 1024;
    private const int RetainedBufferChars = 1024;
    private const int SingleSpanFrameLimit = 16 * 1024;

    private static readonly int DefaultRetryLineBytes = "retry: ".Length + ((long)DefaultRetry.TotalMilliseconds).ToString(CultureInfo.InvariantCulture).Length + 1;

    private readonly PipeWriter writer;
    private readonly StringBuilder buffer = new();
    private readonly Encoder encoder = Encoding.UTF8.GetEncoder();
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool retrySent;

    internal SseClient(HttpResponse response) => writer = response.BodyWriter;

    public bool IsClosed { get; private set; }

    public int PendingRetryBytes => retrySent ? 0 : DefaultRetryLineBytes;

    public Task SendEventAsync(
        string eventType,
        IEnumerable<string> dataLines,
        string? eventId = null,
        TimeSpan? retry = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(dataLines);
        ValidateHeader(eventType, eventId, retry);
        return SendEventCoreAsync(eventType, dataLines, eventId, retry, cancellationToken);
    }

    public Task SendEventUtf8Async(
        string eventType,
        ReadOnlyMemory<byte> utf8Data,
        string? eventId = null,
        TimeSpan? retry = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ValidateHeader(eventType, eventId, retry);
        if (!cancellationToken.IsCancellationRequested && gate.Wait(0, cancellationToken))
        {
            var releaseInFinally = true;
            try
            {
                if (IsClosed)
                {
                    return Task.CompletedTask;
                }

                WriteEventUtf8(eventType, utf8Data.Span, eventId, retry);
                var flush = writer.FlushAsync(cancellationToken);
                if (flush.IsCompletedSuccessfully)
                {
                    var flushed = flush.Result;
                    if (flushed.IsCompleted || flushed.IsCanceled)
                    {
                        IsClosed = true;
                    }

                    return Task.CompletedTask;
                }

                releaseInFinally = false;
                return FinishFlushAndReleaseAsync(flush);
            }
            finally
            {
                if (releaseInFinally)
                {
                    gate.Release();
                }
            }
        }

        return SendEventUtf8CoreAsync(eventType, utf8Data, eventId, retry, cancellationToken);
    }

    public Task CommentAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (ContainsLineBreak(text))
        {
            throw new ArgumentException("The SSE comment must be a single line.", nameof(text));
        }

        return CommentCoreAsync(text, cancellationToken);
    }

    public void Dispose() => gate.Dispose();

    private async Task SendEventCoreAsync(
        string eventType,
        IEnumerable<string> dataLines,
        string? eventId,
        TimeSpan? retry,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed)
            {
                return;
            }

            WriteEvent(eventType, dataLines, eventId, retry);
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task SendEventUtf8CoreAsync(
        string eventType,
        ReadOnlyMemory<byte> utf8Data,
        string? eventId,
        TimeSpan? retry,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed)
            {
                return;
            }

            WriteEventUtf8(eventType, utf8Data.Span, eventId, retry);
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task CommentCoreAsync(string text, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed)
            {
                return;
            }

            var maxLen = 4 + Encoding.UTF8.GetMaxByteCount(text.Length);
            var span = writer.GetSpan(maxLen);
            ": "u8.CopyTo(span);
            var written = 2 + Encoding.UTF8.GetBytes(text, span[2..]);
            "\n\n"u8.CopyTo(span[written..]);
            writer.Advance(written + 2);
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task FinishFlushAndReleaseAsync(ValueTask<FlushResult> flush)
    {
        try
        {
            var flushed = await flush.ConfigureAwait(false);
            if (flushed.IsCompleted || flushed.IsCanceled)
            {
                IsClosed = true;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        var flushed = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (flushed.IsCompleted || flushed.IsCanceled)
        {
            IsClosed = true;
        }
    }

    private void WriteEvent(string eventType, IEnumerable<string> dataLines, string? eventId, TimeSpan? retry)
    {
        if (dataLines is IReadOnlyList<string> list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var line = list[i];
                if (line is null || ContainsLineBreak(line))
                {
                    throw new ArgumentException("Each SSE data line must be non-null and already split; it cannot contain line breaks.", nameof(dataLines));
                }
            }

            WriteHeaderUtf8(eventType, eventId, retry);
            for (var i = 0; i < list.Count; i++)
            {
                writer.Write("data: "u8);
                Encoding.UTF8.GetBytes(list[i], writer);
                writer.Write("\n"u8);
            }

            writer.Write("\n"u8);
            retrySent = true;
            return;
        }

        var local = buffer;
        local.Clear();
        try
        {
            local.Append("event: ").Append(eventType).Append('\n');
            if (eventId is not null)
            {
                local.Append("id: ").Append(eventId).Append('\n');
            }

            if (retry is not null || !retrySent)
            {
                var retryValue = retry ?? DefaultRetry;
                local.Append("retry: ").Append((long)retryValue.TotalMilliseconds).Append('\n');
            }

            foreach (var line in dataLines)
            {
                if (line is null || ContainsLineBreak(line))
                {
                    throw new ArgumentException("Each SSE data line must be non-null and already split; it cannot contain line breaks.", nameof(dataLines));
                }

                local.Append("data: ").Append(line).Append('\n');
            }

            local.Append('\n');

            foreach (var chunk in local.GetChunks())
            {
                encoder.Convert(chunk.Span, writer, flush: false, out _, out _);
            }

            encoder.Convert([], writer, flush: true, out _, out _);
            retrySent = true;
        }
        finally
        {
            encoder.Reset();
            local.Clear();
            if (local.Capacity > MaxRetainedBufferChars)
            {
                local.Capacity = RetainedBufferChars;
            }
        }
    }

    private void WriteEventUtf8(string eventType, ReadOnlySpan<byte> utf8Data, string? eventId, TimeSpan? retry)
    {
        var singleLine = utf8Data.IndexOfAny((byte)'\n', (byte)'\r') < 0;
        if (singleLine)
        {
            var headerMax = EstimateHeaderMaxBytes(eventType, eventId, retry);
            var totalMax = headerMax + 8 + utf8Data.Length;
            if (totalMax <= SingleSpanFrameLimit)
            {
                var span = writer.GetSpan(totalMax);
                var pos = WriteHeaderInto(span, eventType, eventId, retry);
                "data: "u8.CopyTo(span[pos..]);
                pos += 6;
                utf8Data.CopyTo(span[pos..]);
                pos += utf8Data.Length;
                span[pos++] = (byte)'\n';
                span[pos++] = (byte)'\n';
                writer.Advance(pos);
                retrySent = true;
                return;
            }

            WriteHeaderUtf8(eventType, eventId, retry);
            writer.Write("data: "u8);
            writer.Write(utf8Data);
            writer.Write("\n\n"u8);
        }
        else
        {
            WriteHeaderUtf8(eventType, eventId, retry);
            var remaining = utf8Data;
            while (true)
            {
                var idx = remaining.IndexOfAny((byte)'\n', (byte)'\r');
                if (idx < 0)
                {
                    writer.Write("data: "u8);
                    writer.Write(remaining);
                    writer.Write("\n"u8);
                    break;
                }

                writer.Write("data: "u8);
                writer.Write(remaining[..idx]);
                writer.Write("\n"u8);
                remaining = remaining[idx] == (byte)'\r' && idx + 1 < remaining.Length && remaining[idx + 1] == (byte)'\n'
                    ? remaining[(idx + 2)..]
                    : remaining[(idx + 1)..];
            }

            writer.Write("\n"u8);
        }

        retrySent = true;
    }

    private void WriteHeaderUtf8(string eventType, string? eventId, TimeSpan? retry)
    {
        var maxBytes = EstimateHeaderMaxBytes(eventType, eventId, retry);
        var span = writer.GetSpan(maxBytes);
        var pos = WriteHeaderInto(span, eventType, eventId, retry);
        writer.Advance(pos);
    }

    private int EstimateHeaderMaxBytes(string eventType, string? eventId, TimeSpan? retry)
    {
        var maxBytes = 8 + Encoding.UTF8.GetMaxByteCount(eventType.Length);
        if (eventId is not null)
        {
            maxBytes += 5 + Encoding.UTF8.GetMaxByteCount(eventId.Length);
        }

        if (retry is not null || !retrySent)
        {
            maxBytes += 28;
        }

        return maxBytes;
    }

    private int WriteHeaderInto(Span<byte> destination, string eventType, string? eventId, TimeSpan? retry)
    {
        var pos = 0;
        "event: "u8.CopyTo(destination);
        pos += 7;
        pos += Encoding.UTF8.GetBytes(eventType, destination[pos..]);
        destination[pos++] = (byte)'\n';
        if (eventId is not null)
        {
            "id: "u8.CopyTo(destination[pos..]);
            pos += 4;
            pos += Encoding.UTF8.GetBytes(eventId, destination[pos..]);
            destination[pos++] = (byte)'\n';
        }

        if (retry is not null || !retrySent)
        {
            var retryValue = retry ?? DefaultRetry;
            "retry: "u8.CopyTo(destination[pos..]);
            pos += 7;
            Utf8Formatter.TryFormat((long)retryValue.TotalMilliseconds, destination[pos..], out var written);
            pos += written;
            destination[pos++] = (byte)'\n';
        }

        return pos;
    }

    private static void ValidateHeader(string eventType, string? eventId, TimeSpan? retry)
    {
        if (ContainsLineBreak(eventType))
        {
            throw new ArgumentException("The SSE event type must be a single line.", nameof(eventType));
        }

        if (eventId is not null && ContainsLineBreak(eventId))
        {
            throw new ArgumentException("The SSE event id must be a single line.", nameof(eventId));
        }

        if (retry is { } requested && requested < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retry), requested, "The SSE retry interval must not be negative.");
        }
    }

    private static bool ContainsLineBreak(string value) => value.Contains('\n') || value.Contains('\r');
}

internal sealed class SseResult(Func<SseClient, CancellationToken, Task> handler, bool cancelOnShutdown = true) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        var stopping = cancelOnShutdown
            ? httpContext.RequestServices.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None
            : CancellationToken.None;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted, stopping);
        var cancellationToken = linked.Token;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache, no-store, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        if (httpContext.Request.Protocol == HttpProtocol.Http11)
        {
            response.Headers.Connection = "keep-alive";
        }

        await response.StartAsync(cancellationToken).ConfigureAwait(false);
        using var client = new SseClient(response);
        await handler(client, cancellationToken).ConfigureAwait(false);
    }
}
