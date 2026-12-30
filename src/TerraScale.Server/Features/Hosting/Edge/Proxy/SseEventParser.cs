using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

internal sealed record SseEvent(string Event, string Data);
internal sealed record SseEventsBatch(IReadOnlyList<SseEvent> Events);
internal readonly union SseFeedResult(SseEventsBatch, HostFailure);

internal sealed class SseEventParser(int maxEventBytes, int maxLineBytes, int maxEventNameBytes) : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly byte[] DataField = "data"u8.ToArray();
    private static readonly byte[] EventField = "event"u8.ToArray();
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    private readonly MemoryStream lineBuffer = new();
    private readonly MemoryStream dataBuffer = new();
    private readonly MemoryStream eventBuffer = new();
    private readonly int maxEventBytes = maxEventBytes > 0 ? maxEventBytes : throw new ArgumentOutOfRangeException(nameof(maxEventBytes));
    private readonly int maxLineBytes = maxLineBytes > 0 ? maxLineBytes : throw new ArgumentOutOfRangeException(nameof(maxLineBytes));
    private readonly int maxEventNameBytes = maxEventNameBytes > 0 ? maxEventNameBytes : throw new ArgumentOutOfRangeException(nameof(maxEventNameBytes));

    private int bomMatched;
    private bool bomDone;
    private bool pendingCr;
    private bool hasData;
    private long eventBytes;

    public SseFeedResult Feed(ReadOnlySpan<byte> chunk)
    {
        List<SseEvent>? events = null;
        var index = 0;

        if (!bomDone)
        {
            while (index < chunk.Length && !bomDone)
            {
                var b = chunk[index];
                if (b == Bom[bomMatched])
                {
                    bomMatched++;
                    index++;
                    if (bomMatched == Bom.Length)
                    {
                        bomDone = true;
                    }
                }
                else
                {
                    bomDone = true;
                    if (bomMatched > 0)
                    {
                        var prefix = Bom.AsSpan(0, bomMatched);
                        for (var p = 0; p < prefix.Length; p++)
                        {
                            if (ProcessByte(prefix[p], ref events) is { } prefixFailure)
                            {
                                return prefixFailure;
                            }
                        }
                    }
                }
            }
        }

        while (index < chunk.Length)
        {
            var span = chunk[index..];
            if (pendingCr)
            {
                pendingCr = false;
                if (span[0] == (byte)'\n')
                {
                    index++;
                    continue;
                }
            }

            var breakIndex = span.IndexOfAny((byte)'\n', (byte)'\r');
            if (breakIndex < 0)
            {
                if (AppendLineSegment(span) is { } appendFailure)
                {
                    return appendFailure;
                }

                break;
            }

            if (breakIndex > 0)
            {
                if (AppendLineSegment(span[..breakIndex]) is { } appendFailure)
                {
                    return appendFailure;
                }
            }

            var delim = span[breakIndex];
            index += breakIndex + 1;
            if (delim == (byte)'\r')
            {
                if (index < chunk.Length)
                {
                    if (chunk[index] == (byte)'\n')
                    {
                        index++;
                    }
                }
                else
                {
                    pendingCr = true;
                }
            }

            if (ProcessLine(ref events) is { } lineFailure)
            {
                return lineFailure;
            }
        }

        return new SseEventsBatch(events is null ? [] : events);
    }

    private HostFailure? ProcessByte(byte b, ref List<SseEvent>? events)
    {
        if (pendingCr)
        {
            pendingCr = false;
            if (b == (byte)'\n')
            {
                return null;
            }
        }

        if (b is (byte)'\n' or (byte)'\r')
        {
            if (b == (byte)'\r')
            {
                pendingCr = true;
            }

            return ProcessLine(ref events);
        }

        Span<byte> single = [b];
        return AppendLineSegment(single);
    }

    private HostFailure? AppendLineSegment(ReadOnlySpan<byte> segment)
    {
        if (lineBuffer.Length + segment.Length > maxLineBytes)
        {
            return HostFailure.Limit("An upstream event line exceeded the size limit.");
        }

        if (eventBytes + segment.Length > maxEventBytes)
        {
            return HostFailure.Limit("An upstream event exceeded the size limit.");
        }

        lineBuffer.Write(segment);
        eventBytes += segment.Length;
        return null;
    }

    private HostFailure? ProcessLine(ref List<SseEvent>? events)
    {
        if (lineBuffer.Length == 0)
        {
            Dispatch(ref events);
            return null;
        }

        eventBytes++;
        if (eventBytes > maxEventBytes)
        {
            return HostFailure.Limit("An upstream event exceeded the size limit.");
        }

        var line = lineBuffer.GetBuffer().AsSpan(0, (int)lineBuffer.Length);
        lineBuffer.SetLength(0);

        if (line[0] == (byte)':')
        {
            return null;
        }

        var colon = line.IndexOf((byte)':');
        ReadOnlySpan<byte> field;
        ReadOnlySpan<byte> value;
        if (colon < 0)
        {
            field = line;
            value = [];
        }
        else
        {
            field = line[..colon];
            value = line[(colon + 1)..];
            if (value.Length > 0 && value[0] == (byte)' ')
            {
                value = value[1..];
            }
        }

        if (field.SequenceEqual(DataField))
        {
            if (hasData)
            {
                dataBuffer.WriteByte((byte)'\n');
            }

            dataBuffer.Write(value);
            hasData = true;
        }
        else if (field.SequenceEqual(EventField))
        {
            if (value.Length > maxEventNameBytes)
            {
                return HostFailure.Limit("An upstream event name exceeded the size limit.");
            }

            eventBuffer.SetLength(0);
            eventBuffer.Write(value);
        }

        return null;
    }

    private void Dispatch(ref List<SseEvent>? events)
    {
        if (!hasData)
        {
            ResetEvent();
            return;
        }

        var eventName = eventBuffer.Length == 0
            ? "message"
            : Utf8.GetString(eventBuffer.GetBuffer(), 0, (int)eventBuffer.Length);
        var data = Utf8.GetString(dataBuffer.GetBuffer(), 0, (int)dataBuffer.Length);

        events ??= [];
        events.Add(new SseEvent(eventName, data));
        ResetEvent();
    }

    private void ResetEvent()
    {
        eventBuffer.SetLength(0);
        dataBuffer.SetLength(0);
        hasData = false;
        eventBytes = 0;
    }

    public void Dispose()
    {
        lineBuffer.Dispose();
        dataBuffer.Dispose();
        eventBuffer.Dispose();
    }
}
