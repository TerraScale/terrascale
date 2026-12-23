using System.Buffers;
using System.Buffers.Binary;

namespace TerraScale.Functions.Protocol;

public sealed class FrameChannel(Stream stream) : IDisposable
{
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly byte[] prefix = new byte[FrameLimits.PrefixBytes];

    public void Dispose()
    {
        writeGate.Dispose();
        stream.Dispose();
    }

    public async ValueTask<FrameRead> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!await FillAsync(prefix, cancellationToken).ConfigureAwait(false))
            {
                return new FrameClosed();
            }
        }
        catch (IOException)
        {
            return new FrameClosed();
        }

        var body = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        var kind = (FrameKind)BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(4));
        var runner = BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(8));
        var id = BinaryPrimitives.ReadInt64LittleEndian(prefix.AsSpan(12));
        var header = BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(20));
        if (!Enum.IsDefined(kind))
        {
            return new FrameViolation($"unknown frame kind {(ushort)kind}");
        }

        var max = FrameLimits.MaxBodyBytes(kind);

        if (body < 0 || body > max || header < 0 || header > body || header > FrameLimits.MaxHeaderBytes)
        {
            return new FrameViolation($"{kind} frame of {body} bytes with a {header} byte header is out of bounds");
        }

        var buffer = new byte[body];
        try
        {
            if (!await FillAsync(buffer, cancellationToken).ConfigureAwait(false))
            {
                return new FrameClosed();
            }
        }
        catch (IOException)
        {
            return new FrameClosed();
        }

        return new Frame(kind, runner, id, buffer.AsMemory(0, header), buffer.AsMemory(header));
    }

    public bool Write(Frame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var (buffer, length) = Encode(frame);
        if (buffer is null)
        {
            return false;
        }

        writeGate.Wait();
        try
        {
            stream.Write(buffer, 0, length);
            stream.Flush();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            _ = writeGate.Release();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async ValueTask<bool> WriteAsync(Frame frame, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var (buffer, length) = Encode(frame);
        if (buffer is null)
        {
            return false;
        }

        try
        {
            try
            {
                await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            try
            {
                await stream.WriteAsync(buffer.AsMemory(0, length), CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                _ = writeGate.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static (byte[]? Buffer, int Length) Encode(Frame frame)
    {
        var body = frame.Header.Length + frame.Payload.Length;
        if (!Enum.IsDefined(frame.Kind) || body > FrameLimits.MaxBodyBytes(frame.Kind) || frame.Header.Length > FrameLimits.MaxHeaderBytes)
        {
            return (null, 0);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(body + FrameLimits.PrefixBytes);
        BinaryPrimitives.WriteInt32LittleEndian(buffer, body);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)frame.Kind);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), frame.Runner);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(12), frame.Id);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(20), frame.Header.Length);
        frame.Header.Span.CopyTo(buffer.AsSpan(FrameLimits.PrefixBytes));
        frame.Payload.Span.CopyTo(buffer.AsSpan(FrameLimits.PrefixBytes + frame.Header.Length));
        return (buffer, body + FrameLimits.PrefixBytes);
    }

    private async ValueTask<bool> FillAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return false;
            }

            read += count;
        }

        return true;
    }
}
