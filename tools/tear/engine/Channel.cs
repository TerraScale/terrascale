using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TerraScale.TearHost;

public interface IFrameChannel : IAsyncDisposable
{
    Task<string?> ReadLineAsync(CancellationToken cancellationToken);

    Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken);
}

public sealed class StreamChannel(Stream stream, StreamReader reader) : IFrameChannel
{
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);

    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        reader.Dispose();
        await stream.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed class FdChannel(Stream input, Stream output, StreamReader reader) : IFrameChannel
{
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);

    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await using (output.ConfigureAwait(false))
        await using (input.ConfigureAwait(false))
        {
            reader.Dispose();
        }
    }
}

public static class ChannelFactory
{
    public static async Task<IFrameChannel> OpenAsync(CancellationToken cancellationToken)
    {
        var fds = ParseChannelFds(Environment.GetEnvironmentVariable("TEAR_CHANNEL_FDS"));
        Environment.SetEnvironmentVariable("TEAR_CHANNEL_FDS", null);
        var channelAddr = Environment.GetEnvironmentVariable("TEAR_CHANNEL_ADDR");
        Environment.SetEnvironmentVariable("TEAR_CHANNEL_ADDR", null);
        var socketPath = Environment.GetEnvironmentVariable("TEAR_SOCKET");
        if (fds is { } pair)
        {
            var inputHandle = new SafeFileHandle((nint)pair.Input, ownsHandle: true);
            var outputHandle = new SafeFileHandle((nint)pair.Output, ownsHandle: pair.Input != pair.Output);
            try
            {
                var input = new FileStream(inputHandle, FileAccess.Read, bufferSize: 8192);
                var output = new FileStream(outputHandle, FileAccess.Write, bufferSize: 8192);
                return new FdChannel(input, output, CreateReader(input));
            }
            catch
            {
                inputHandle.Dispose();
                outputHandle.Dispose();
                throw;
            }
        }

        if (!string.IsNullOrEmpty(channelAddr))
        {
            var (host, port) = ParseChannelAddr(channelAddr);
            return await ConnectAsync(new DnsEndPoint(host, port), cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(socketPath))
        {
            return await ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken).ConfigureAwait(false);
        }

        var stdin = Console.OpenStandardInput();
        return new FdChannel(stdin, Console.OpenStandardOutput(), CreateReader(stdin));
    }

    private static StreamReader CreateReader(Stream stream) =>
        new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);

    private static async Task<StreamChannel> ConnectAsync(EndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = endpoint is UnixDomainSocketEndPoint
            ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
            : new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            var channel = new StreamChannel(stream, CreateReader(stream));
            if (endpoint is UnixDomainSocketEndPoint)
            {
                var name = Environment.GetEnvironmentVariable("TEAR_HOST") ?? "main";
                var hello = JsonSerializer.Serialize(new { v = 4, hello = "host", name }) + "\n";
                await channel.WriteAsync(Encoding.UTF8.GetBytes(hello), cancellationToken).ConfigureAwait(false);
            }

            return channel;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private readonly record struct ChannelFds(int Input, int Output);

    private static ChannelFds? ParseChannelFds(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var comma = trimmed.IndexOf(',');
        if (comma <= 0 || comma == trimmed.Length - 1 || trimmed.IndexOf(',', comma + 1) >= 0)
        {
            return null;
        }

        var left = trimmed[..comma].Trim();
        var right = trimmed[(comma + 1)..].Trim();
        if (!IsDecimal(left) || !IsDecimal(right))
        {
            return null;
        }

        if (!int.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var input)
            || !int.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var output))
        {
            return null;
        }

        return new ChannelFds(input, output);
    }

    private static (string Host, int Port) ParseChannelAddr(string value)
    {
        var trimmed = value.Trim();
        if (IPEndPoint.TryParse(trimmed, out var ipEndPoint) && ipEndPoint.Port > 0)
        {
            return (ipEndPoint.Address.ToString(), ipEndPoint.Port);
        }

        var idx = trimmed.LastIndexOf(':');
        if (idx > 0 && int.TryParse(trimmed[(idx + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            var host = trimmed[..idx];
            if (host.Length >= 2 && host[0] == '[' && host[^1] == ']')
            {
                host = host[1..^1];
            }

            return (host, port);
        }

        return ("127.0.0.1", int.Parse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture));
    }

    private static bool IsDecimal(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}

public sealed class ChunkedChannel(IFrameChannel inner) : IAsyncDisposable
{
    private const int MaxFrameBytes = 1_048_576;
    private const int MaxReassembledBytes = 64 * 1024 * 1024;
    private const int MaxChunksPerFrame = 4096;
    private const int MaxInFlightStreams = 16;
    private const int ChunkEnvelopeOverhead = 128;

    private readonly Dictionary<string, ChunkEntry> _inFlight = new(StringComparer.Ordinal);
    private long _nextStreamId = 1;
    private long _totalInFlightBytes;

    private sealed class ChunkEntry(int total)
    {
        public int Total { get; } = total;

        public byte[]?[] Parts { get; } = new byte[total][];

        public int Received { get; set; }

        public long Bytes { get; set; }
    }

    public async Task<string?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await inner.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                if (_inFlight.Count > 0)
                {
                    throw new ProtocolErrorException($"truncated chunked frame at EOF ({_inFlight.Count} incomplete stream(s))", null);
                }

                return null;
            }

            if (line.Length == 0)
            {
                continue;
            }

            var assembled = PushLine(line);
            if (assembled is not null)
            {
                return assembled;
            }
        }
    }

    public async Task WriteFrameAsync(string frame, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(frame.EndsWith('\n') ? frame : frame + "\n");
        if (bytes.Length <= MaxFrameBytes)
        {
            await inner.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (bytes.Length > MaxReassembledBytes)
        {
            throw new ProtocolErrorException($"frame too large: {bytes.Length} bytes exceeds limit {MaxReassembledBytes}", null);
        }

        var streamId = _nextStreamId.ToString(CultureInfo.InvariantCulture);
        _nextStreamId++;
        var maxB64 = MaxFrameBytes - ChunkEnvelopeOverhead;
        var rawPerChunk = (maxB64 / 4) * 3;
        var total = (bytes.Length + rawPerChunk - 1) / rawPerChunk;
        for (var seq = 0; seq < total; seq++)
        {
            var start = seq * rawPerChunk;
            var length = Math.Min(rawPerChunk, bytes.Length - start);
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteNumber("v", 4);
                writer.WritePropertyName("chunk");
                writer.WriteStartObject();
                writer.WriteString("id", streamId);
                writer.WriteNumber("seq", seq);
                writer.WriteNumber("total", total);
                writer.WriteBase64String("data", bytes.AsSpan(start, length));
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.Flush();
            }

            buffer.Write("\n"u8);
            await inner.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await inner.DisposeAsync().ConfigureAwait(false);

    private string? PushLine(string line)
    {
        var byteLen = Encoding.UTF8.GetByteCount(line);
        if (byteLen > MaxFrameBytes)
        {
            throw new ProtocolErrorException($"frame too large: {byteLen} bytes exceeds limit {MaxFrameBytes}", null);
        }

        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{') || !trimmed.Contains("\"chunk\"", StringComparison.Ordinal))
        {
            return line;
        }

        System.Text.Json.JsonDocument? doc;
        try
        {
            doc = System.Text.Json.JsonDocument.Parse(trimmed);
        }
        catch (System.Text.Json.JsonException)
        {
            return line;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object || !root.TryGetProperty("chunk", out var chunk))
            {
                return line;
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name is not ("v" or "chunk"))
                {
                    throw new ProtocolErrorException($"chunk: unknown envelope field '{prop.Name}'", null);
                }
            }

            if (!root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var v) || v != 4)
            {
                throw new ProtocolErrorException("chunk: unsupported protocol version", null);
            }

            if (chunk.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                throw new ProtocolErrorException("chunk: 'chunk' must be an object", null);
            }

            foreach (var prop in chunk.EnumerateObject())
            {
                if (prop.Name is not ("id" or "seq" or "total" or "data"))
                {
                    throw new ProtocolErrorException($"chunk: unknown field '{prop.Name}'", null);
                }
            }

            if (!chunk.TryGetProperty("id", out var idElement) || idElement.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                throw new ProtocolErrorException("chunk: 'id' must be a decimal u64 string", null);
            }

            var idStr = idElement.GetString() ?? string.Empty;
            if (!Protocol.IsDecimalU64String(idStr) || !ulong.TryParse(idStr, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                throw new ProtocolErrorException("chunk: 'id' must be a decimal u64 string", null);
            }

            if (id > Protocol.MaxSafeInteger)
            {
                throw new ProtocolErrorException($"chunk: id {idStr} exceeds MAX_ID", null);
            }

            if (!chunk.TryGetProperty("total", out var totalElement) || totalElement.ValueKind != JsonValueKind.Number
                || !totalElement.TryGetInt32(out var total) || total < 1)
            {
                throw new ProtocolErrorException("chunk: 'total' must be at least 1", null);
            }

            if (total > MaxChunksPerFrame)
            {
                throw new ProtocolErrorException($"chunk: 'total' {total} exceeds limit {MaxChunksPerFrame}", null);
            }

            if (!chunk.TryGetProperty("seq", out var seqElement) || seqElement.ValueKind != JsonValueKind.Number
                || !seqElement.TryGetInt32(out var seq) || seq < 0 || seq >= total)
            {
                throw new ProtocolErrorException("chunk: seq is out of range for total", null);
            }

            if (!chunk.TryGetProperty("data", out var dataElement) || dataElement.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                throw new ProtocolErrorException("chunk: invalid base64 payload", null);
            }

            var dataStr = dataElement.GetString() ?? string.Empty;
            if (dataStr.AsSpan().ContainsAny(" \t\r\n"))
            {
                throw new ProtocolErrorException("chunk: invalid base64 payload", null);
            }

            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(dataStr);
            }
            catch (FormatException)
            {
                throw new ProtocolErrorException("chunk: invalid base64 payload", null);
            }

            if (total > 1 && decoded.Length == 0)
            {
                throw new ProtocolErrorException("chunk: empty payload in multi-chunk frame", null);
            }

            if (!_inFlight.ContainsKey(idStr) && _inFlight.Count >= MaxInFlightStreams)
            {
                throw new ProtocolErrorException("chunk: too many concurrent in-flight streams", null);
            }

            if (_inFlight.TryGetValue(idStr, out var existing))
            {
                if (existing.Total != total)
                {
                    RemoveStream(idStr);
                    throw new ProtocolErrorException("chunk: stream changed total", null);
                }

                if (existing.Parts[seq] is not null)
                {
                    RemoveStream(idStr);
                    throw new ProtocolErrorException("chunk: duplicate seq for stream", null);
                }
            }

            var nextTotalBytes = _totalInFlightBytes + decoded.Length;
            if (nextTotalBytes > MaxReassembledBytes)
            {
                RemoveStream(idStr);
                throw new ProtocolErrorException("chunk: frame too large", null);
            }

            var entry = existing ?? new ChunkEntry(total);
            if (existing is null)
            {
                _inFlight[idStr] = entry;
            }

            entry.Bytes += decoded.Length;
            _totalInFlightBytes = nextTotalBytes;
            entry.Parts[seq] = decoded;
            entry.Received++;
            if (entry.Received < entry.Total)
            {
                return null;
            }

            var finished = RemoveStream(idStr)!;
            return Encoding.UTF8.GetString(JoinParts(finished));
        }
    }

    private ChunkEntry? RemoveStream(string id)
    {
        if (!_inFlight.TryGetValue(id, out var entry))
        {
            return null;
        }

        _inFlight.Remove(id);
        _totalInFlightBytes -= entry.Bytes;
        return entry;
    }

    private static byte[] JoinParts(ChunkEntry entry)
    {
        var buffer = new byte[entry.Bytes];
        var offset = 0;
        foreach (var part in entry.Parts)
        {
            part!.CopyTo(buffer, offset);
            offset += part.Length;
        }

        return buffer;
    }
}
