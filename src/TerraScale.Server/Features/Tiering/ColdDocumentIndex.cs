using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;
using ZstdSharp;

namespace TerraScale.Server.Features.Tiering;

public sealed record ColdBlock(long Offset, int Length, int RawLength, string Sha256);

public sealed record ColdDocumentIndex(int Levels, ColdBlock Root, bool IndependentDeletes);

internal sealed record ColdEntry(string Collection, string FirstId, ColdBlock Block);

internal sealed class ColdDocumentWriter(PipeWriter output, Action<ColdBlock, byte[]> cachePage, CancellationToken token) : IDisposable
{
    internal const int TargetBytes = 64 * 1024;
    internal const int MaxBlockBytes = 8 * 1024 * 1024;
    internal const int Fanout = 128;
    private readonly Compressor _compressor = new(SnapshotStreamCodec.Level);
    private readonly ArrayBufferWriter<byte> _data = new(TargetBytes);
    private readonly List<ColdEntry> _entries = [];
    private readonly List<ColdEntry> _pages = [];
    private string? _collection;
    private string _firstId = string.Empty;
    private long _offset;

    public void Dispose() => _compressor.Dispose();

    public async Task<ColdDocumentIndex?> BuildAsync(string snapshotPath)
    {
        try
        {
            var outcome = await DocumentEngine.StreamSnapshotDocumentsAsync(snapshotPath, AppendAsync, token);
            if (outcome is not SnapshotDocumentsWritten written || _collection is null)
            {
                return null;
            }

            await FlushDataAsync();
            var levels = 1;
            if (_pages.Count > 0)
            {
                if (_entries.Count > 0)
                {
                    await FlushPageAsync(_entries, _pages);
                }

                levels++;
                while (_pages.Count > Fanout)
                {
                    var next = new List<ColdEntry>();
                    foreach (var group in _pages.Chunk(Fanout))
                    {
                        await FlushPageAsync(group, next);
                    }

                    _pages.Clear();
                    _pages.AddRange(next);
                    levels++;
                }
            }

            var root = WritePage(_pages.Count > 0 ? _pages : _entries);
            await output.FlushAsync(token);
            return new ColdDocumentIndex(levels, root, written.IndependentDeletes);
        }
        finally
        {
            await output.CompleteAsync();
        }
    }

    private async ValueTask<bool> AppendAsync(string collection, string id, ReadOnlyMemory<byte> document)
    {
        if (document.IsEmpty)
        {
            if (_collection is not null)
            {
                await FlushDataAsync();
            }

            _collection = collection;
            _firstId = string.Empty;
            return true;
        }

        var size = 5 + id.Length + document.Length;
        if (size > MaxBlockBytes || !Identifiers.IsValidDocumentId(id))
        {
            return false;
        }

        if (_data.WrittenCount > 0 && _data.WrittenCount + size > TargetBytes)
        {
            await FlushDataAsync();
            _firstId = id;
        }

        var span = _data.GetSpan(size);
        span[0] = (byte)id.Length;
        BinaryPrimitives.WriteInt32LittleEndian(span[1..], document.Length);
        Encoding.ASCII.GetBytes(id, span[5..]);
        document.Span.CopyTo(span[(5 + id.Length)..]);
        _data.Advance(size);
        return true;
    }

    private async ValueTask FlushDataAsync()
    {
        var block = WriteBlock(_data.WrittenSpan);
        _entries.Add(new ColdEntry(_collection!, _firstId, block));
        _data.ResetWrittenCount();
        if (_entries.Count == Fanout)
        {
            await FlushPageAsync(_entries, _pages);
            _entries.Clear();
        }

        await output.FlushAsync(token);
    }

    private async ValueTask FlushPageAsync(IReadOnlyList<ColdEntry> entries, List<ColdEntry> parent)
    {
        var block = WritePage(entries);
        parent.Add(entries[0] with { Block = block });
        await output.FlushAsync(token);
    }

    private ColdBlock WritePage(IReadOnlyList<ColdEntry> entries)
    {
        var page = JsonSerializer.SerializeToUtf8Bytes(entries, ServerJson.Options);
        var block = WriteBlock(page);
        if (page.Length <= TargetBytes)
        {
            cachePage(block, page);
        }

        return block;
    }

    private ColdBlock WriteBlock(ReadOnlySpan<byte> data)
    {
        token.ThrowIfCancellationRequested();
        var buffer = output.GetSpan(Compressor.GetCompressBound(data.Length));
        var length = _compressor.Wrap(data, buffer);
        var hash = Convert.ToHexStringLower(SHA256.HashData(buffer[..length]));
        var block = new ColdBlock(_offset, length, data.Length, hash);
        output.Advance(length);
        _offset += length;
        return block;
    }
}
