using System.Buffers;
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

        return SendEventCoreAsync(eventType, dataLines, eventId, retry, cancellationToken);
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

    private async Task CommentCoreAsync(string text, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed)
            {
                return;
            }

            writer.Write(": "u8);
            Encoding.UTF8.GetBytes(text, writer);
            writer.Write("\n\n"u8);
            await FlushAsync(cancellationToken).ConfigureAwait(false);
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
        response.Headers.CacheControl = "no-cache, no-store";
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
