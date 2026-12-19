using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Mcp;

internal sealed class McpResponse(string tool, int status, ReadOnlyMemory<byte> json, string? bookmark = null, object? cache = null, Dictionary<string, string>? headers = null, bool base64 = false)
{
    private JsonElement? parsed;
    public JsonElement Data => parsed ??= JsonElement.Parse(json.Span);
    public bool Ok => status is >= 200 and < 300;

    public void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("tool"u8, tool);
        writer.WriteNumber("status"u8, status);
        writer.WritePropertyName("data"u8);
        writer.WriteRawValue(json.Span, skipInputValidation: true);
        if (base64)
        {
            writer.WriteString("encoding"u8, "base64"u8);
        }
        if (headers is not null)
        {
            writer.WriteStartObject("headers"u8);
            foreach (var (name, value) in headers)
            {
                writer.WriteString(name, value);
            }
            writer.WriteEndObject();
        }
        if (bookmark is not null)
        {
            writer.WriteString("bookmark"u8, bookmark);
        }
        if (cache is not null)
        {
            writer.WritePropertyName("cache"u8);
            JsonSerializer.Serialize(writer, cache, ServerJson.Options);
        }
        writer.WriteBoolean("ok"u8, Ok);
        writer.WriteEndObject();
    }
}

internal sealed class McpPipeline(TimeProvider timeProvider)
{
    public const string ProjectHeader = "X-TerraScale-Project";
    public const string DatabaseHeader = "X-TerraScale-Database";
    public RequestDelegate Dispatch { private get; set; } = null!;

    public async Task<McpResponse> SendAsync(HttpContext parent, McpOperation op, JsonElement args, JsonElement options = default, string? keyProject = null)
    {
        var bound = McpBinding.Bind(parent, op, args, options, keyProject);
        return bound switch
        {
            McpRequest request => await RunAsync(parent, op, request),
            McpInvalid error => Failure(op, 400, error.Message),
        };
    }

    private static McpResponse Failure(McpOperation op, int status, string message) =>
        new(op.Name, status, JsonSerializer.SerializeToUtf8Bytes(new { message }, ServerJson.Options));

    private async Task<McpResponse> RunAsync(HttpContext parent, McpOperation op, McpRequest bound)
    {
        await using var scope = parent.RequestServices.CreateAsyncScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(op.Category == "Realtime" ? 2 : 30), timeProvider);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(parent.RequestAborted, timeout.Token);
        using var output = new McpBuffer(cancellation);
        using var input = bound.CanHaveBody ? new MemoryStream(bound.Body, writable: false) : null;
        var response = new McpResponseFeature();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(response);
        context.Features.Set<IHttpRequestBodyDetectionFeature>(bound);
        context.Features.Set(op);
        context.RequestServices = scope.ServiceProvider;
        context.RequestAborted = cancellation.Token;
        context.Connection.RemoteIpAddress = parent.Connection.RemoteIpAddress;
        context.Response.Body = output;
        var request = context.Request;
        request.Scheme = parent.Request.Scheme;
        request.Host = parent.Request.Host;
        request.Protocol = parent.Request.Protocol;
        request.Method = op.Method;
        request.Path = bound.Path;
        request.QueryString = bound.Query;
        request.Headers.Authorization = parent.Request.Headers.Authorization;
        request.Headers[ProjectHeader] = bound.Project;
        request.Headers[DatabaseHeader] = bound.Database;
        request.Headers[ReadCacheHeaders.BookmarkHeader] = bound.Bookmark;
        foreach (var (name, value) in bound.Headers)
        {
            request.Headers[name] = value;
        }
        if (bound.Bypass)
        {
            request.Headers.CacheControl = "no-cache";
        }
        if (bound.CanHaveBody)
        {
            request.Body = input!;
            request.ContentLength = bound.Body.Length;
            request.ContentType = op.ContentType;
        }

        try
        {
            await Dispatch(context);
            await response.StartAsync();
            await context.Response.CompleteAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested && !parent.RequestAborted.IsCancellationRequested)
        {
        }
        finally
        {
            await response.FinishAsync();
        }

        if (output.Overflow)
        {
            return Failure(op, 413, "Response exceeds 256 KiB. Use a smaller limit or narrower projection.");
        }
        if (cancellation.IsCancellationRequested && (output.Length == 0 || op.Category != "Realtime"))
        {
            return Failure(op, 504, "Operation timed out.");
        }
        var headers = response.Headers;
        var contentType = context.Response.ContentType;
        var (data, base64) = op.Method == "HEAD" ? (Null, false) : ReadData(output, contentType);
        return new(op.Name, response.StatusCode, data, headers[ReadCacheHeaders.BookmarkHeader].FirstOrDefault(),
            headers.CacheControl.Count + headers.ETag.Count == 0 ? null : new { control = headers.CacheControl.FirstOrDefault(), etag = headers.ETag.FirstOrDefault() },
            Exposed(headers, contentType), base64);
    }

    private static readonly ReadOnlyMemory<byte> Null = "null"u8.ToArray();
    private static readonly string[] Visible = ["Location", "Retry-After", "Content-Disposition", "X-TerraScale-Regions", "X-TerraScale-Bookmark-Status", "X-TerraScale-Replication-Status"];
    private static readonly UTF8Encoding Strict = new(false, true);

    private static Dictionary<string, string>? Exposed(IHeaderDictionary headers, string? contentType)
    {
        Dictionary<string, string>? exposed = null;
        if (contentType is not null && !IsJson(contentType))
        {
            (exposed = new(StringComparer.Ordinal))["Content-Type"] = contentType;
        }
        foreach (var name in Visible)
        {
            if (headers.TryGetValue(name, out var value) && value.Count > 0)
            {
                (exposed ??= new(StringComparer.Ordinal))[name] = value.ToString();
            }
        }
        return exposed;
    }

    private static bool IsJson(string contentType) =>
        contentType.Contains("json", StringComparison.OrdinalIgnoreCase) && !contentType.Contains("ndjson", StringComparison.OrdinalIgnoreCase);

    private static (ReadOnlyMemory<byte> Data, bool Base64) ReadData(MemoryStream output, string? contentType)
    {
        var bytes = output.GetBuffer().AsMemory(0, (int)output.Length);
        if (bytes.IsEmpty)
        {
            return (Null, false);
        }
        if (contentType is not null && IsJson(contentType))
        {
            try
            {
                var reader = new Utf8JsonReader(bytes.Span);
                if (reader.Read() && reader.TrySkip() && !reader.Read())
                {
                    return (bytes, false);
                }
            }
            catch (JsonException)
            {
            }
        }
        string text;
        try
        {
            text = Strict.GetString(bytes.Span);
        }
        catch (DecoderFallbackException)
        {
            return (JsonSerializer.SerializeToUtf8Bytes(Convert.ToBase64String(bytes.Span), ServerJson.Options), true);
        }
        return text.Contains('\0', StringComparison.Ordinal)
            ? (JsonSerializer.SerializeToUtf8Bytes(Convert.ToBase64String(bytes.Span), ServerJson.Options), true)
            : (JsonSerializer.SerializeToUtf8Bytes(text, ServerJson.Options), false);
    }

    private sealed class McpResponseFeature : HttpResponseFeature
    {
        private Stack<(Func<object, Task> Callback, object State)>? starting;
        private Stack<(Func<object, Task> Callback, object State)>? completed;
        public override void OnStarting(Func<object, Task> callback, object state) => (starting ??= new()).Push((callback, state));
        public override void OnCompleted(Func<object, Task> callback, object state) => (completed ??= new()).Push((callback, state));

        public async Task StartAsync()
        {
            while (starting is not null && starting.TryPop(out var item))
            {
                await item.Callback(item.State);
            }
        }

        public async Task FinishAsync()
        {
            while (completed is not null && completed.TryPop(out var item))
            {
                await item.Callback(item.State);
            }
        }
    }

    private sealed class McpBuffer(CancellationTokenSource cancellation) : MemoryStream
    {
        public bool Overflow { get; private set; }
        private bool Fits(int count)
        {
            if (count <= 256 * 1024 - Position)
            {
                return true;
            }
            Overflow = true;
            cancellation.Cancel();
            return false;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Fits(count))
            {
                base.Write(buffer, offset, count);
            }
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Fits(buffer.Length))
            {
                base.Write(buffer);
            }
        }

        public override void WriteByte(byte value)
        {
            if (Fits(1))
            {
                base.WriteByte(value);
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }
    }
}
