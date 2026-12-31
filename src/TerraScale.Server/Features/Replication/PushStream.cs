using System.Buffers;
using System.Buffers.Binary;

namespace TerraScale.Server.Features.Replication;

internal static class PushStream
{
    public const string Protocol = "ts-push-v1";
    public const string Path = "internal/replication/stream";
    public const int MaxPushBytes = 65536;
    public const int MaxAckBytes = 1024;
    public const int Prefix = sizeof(int);
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);

    public static async ValueTask WriteAsync(Stream stream, int length, ReadOnlyMemory<byte> body, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Prefix + body.Length);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, length);
            body.CopyTo(buffer.AsMemory(Prefix));
            await stream.WriteAsync(buffer.AsMemory(0, Prefix + body.Length), token);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async ValueTask<int> ReadAsync(Stream stream, Memory<byte> buffer, CancellationToken token)
    {
        await stream.ReadExactlyAsync(buffer[..Prefix], token);
        return BinaryPrimitives.ReadInt32LittleEndian(buffer.Span);
    }
}
