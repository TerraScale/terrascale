using System.Buffers;
using TerraScale.Engine.Storage;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Tiering;

internal sealed class SnapshotReadBuffers : IDisposable
{
    private List<byte[]>? _rented;

    internal Memory<byte> Rent(int length)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        (_rented ??= []).Add(buffer);
        return buffer.AsMemory(0, length);
    }

    public void Dispose()
    {
        if (_rented is null) { return; }
        foreach (var buffer in _rented) { ArrayPool<byte>.Shared.Return(buffer); }
        _rented = null;
    }
}

internal sealed class SnapshotBlockCache
{
    private readonly record struct Block(byte[] Bytes, int RawLength);

    private readonly BoundedLruCache<Block> _blocks = new(12 * 1024 * 1024, static block => Math.Max(4096, block.Bytes.Length));
    private readonly BoundedLruCache<byte[]> _recent = new(1024 * 1024, static bytes => bytes.Length);

    private static bool ShouldPack(int length, int compressed) =>
        length >= 32 * 1024 && length <= SnapshotRanges.FrameSize && compressed > 0 && compressed <= length * 2 / 3;

    internal bool TryGet(string key, int rawLength, bool decode, SnapshotReadBuffers? buffers, out ReadOnlyMemory<byte> data)
    {
        if (_recent.TryGet(key, out var recent) && recent.Length == rawLength)
        {
            data = recent;
            return true;
        }

        if (_blocks.TryGet(key, out var block) && block.RawLength == rawLength)
        {
            if (block.Bytes.Length == rawLength)
            {
                data = block.Bytes;
                return true;
            }

            if (decode)
            {
                if (DecodePacked(key, block.Bytes, rawLength, buffers) is { } decoded)
                {
                    data = decoded;
                    return true;
                }

                _blocks.Remove(key);
            }
        }

        data = default;
        return false;
    }

    internal ReadOnlyMemory<byte>? DecodeAndStore(string key, ReadOnlySpan<byte> compressed, int length, SnapshotReadBuffers? buffers)
    {
        if (ShouldPack(length, compressed.Length))
        {
            if (DecodePacked(key, compressed, length, buffers) is not { } decoded) { return null; }
            _blocks.Set(key, new Block(compressed.ToArray(), length));
            return decoded;
        }

        var data = GC.AllocateUninitializedArray<byte>(length);
        if (!SnapshotStreamCodec.TryDecodeBlock(compressed, data)) { return null; }
        if (length <= SnapshotRanges.FrameSize) { SetVerified(key, data); }
        return data;
    }

    internal void SetVerified(string key, byte[] data, ReadOnlySpan<byte> compressed = default)
    {
        if (ShouldPack(data.Length, compressed.Length))
        {
            _blocks.Set(key, new Block(compressed.ToArray(), data.Length));
            _recent.Set(key, data);
            return;
        }

        _blocks.Set(key, new Block(data, data.Length));
    }

    private ReadOnlyMemory<byte>? DecodePacked(string key, ReadOnlySpan<byte> compressed, int length, SnapshotReadBuffers? buffers)
    {
        if (buffers is not null)
        {
            var rented = buffers.Rent(length);
            if (!SnapshotStreamCodec.TryDecodeBlock(compressed, rented.Span)) { return null; }
            return rented;
        }

        var decoded = GC.AllocateUninitializedArray<byte>(length);
        if (!SnapshotStreamCodec.TryDecodeBlock(compressed, decoded)) { return null; }
        _recent.Set(key, decoded);
        return decoded;
    }

    internal void RemovePrefix(string prefix)
    {
        _blocks.RemovePrefix(prefix);
        _recent.RemovePrefix(prefix);
    }
}
