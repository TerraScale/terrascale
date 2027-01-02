using System.Buffers;
using System.Buffers.Binary;
using Microsoft.Data.Sqlite;

namespace TerraScale.Engine.Storage;

public sealed class SnapshotNavigation
{
    private const byte IndexBranch = 2;
    private const byte TableBranch = 5;
    private const byte IndexLeaf = 10;
    private const byte TableLeaf = 13;
    internal const int PageBytes = 4096;
    public const int EntryBytes = sizeof(uint) + PageBytes;
    public const int MaxBytes = EntryBytes * (1024 * 1024 / EntryBytes);
    private readonly Dictionary<uint, int> _pages = [];
    private readonly byte[] _bytes;

    private SnapshotNavigation(byte[] bytes) => _bytes = bytes;

    public int Length => _bytes.Length;

    public static SnapshotNavigation? Decode(byte[] bytes, long length)
    {
        if (bytes.Length is 0 or > MaxBytes || bytes.Length % EntryBytes != 0 || length % PageBytes != 0)
        {
            return null;
        }

        var result = new SnapshotNavigation(bytes);
        for (var offset = 0; offset < bytes.Length; offset += EntryBytes)
        {
            var page = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            if (page == 0 || page > length / PageBytes || !result._pages.TryAdd(page, offset + sizeof(uint)))
            {
                return null;
            }
        }

        return result._pages.ContainsKey(1) ? result : null;
    }

    internal int Copy(long offset, Span<byte> target)
    {
        if (!_pages.TryGetValue((uint)(offset / PageBytes + 1), out var start))
        {
            return 0;
        }

        var index = (int)(offset % PageBytes);
        var count = Math.Min(target.Length, PageBytes - index);
        _bytes.AsSpan(start + index, count).CopyTo(target);
        return count;
    }

    public static byte[]? Capture(string path, long length, CancellationToken token)
    {
        if (length % PageBytes != 0 || token.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            using var input = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (RandomAccess.GetLength(input) != length)
            {
                return null;
            }

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = new Uri(Path.GetFullPath(path)).AbsoluteUri + "?immutable=1",
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                Cache = SqliteCacheMode.Private,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT rootpage, type = 'table' AND tbl_name GLOB 'col_*' AS branches, tbl_name = '_ts_dicts' AS with_overflow
                FROM sqlite_schema
                WHERE rootpage > 0 AND (
                    tbl_name IN ('_ts_meta', '_ts_collections', '_ts_catalog_version', '_ts_dicts', 'sqlite_stat1')
                    OR (tbl_name IN (SELECT 'col_' || name FROM _ts_collections)
                        AND (type = 'table' OR name = 'sqlite_autoindex_' || tbl_name || '_1')))
                ORDER BY tbl_name GLOB 'col_*', branches DESC, rootpage
                LIMIT 256
                """;
            using var reader = command.ExecuteReader();
            var buffer = ArrayPool<byte>.Shared.Rent(MaxBytes);
            try
            {
                var used = 0;
                var seen = new HashSet<uint>();
                var leafDepth = int.MaxValue;
                var usablePageBytes = PageBytes;
                Visit(1, 0, false, false);
                while (used < MaxBytes && !token.IsCancellationRequested && reader.Read())
                {
                    leafDepth = int.MaxValue;
                    Visit((uint)reader.GetInt64(0), 0, reader.GetBoolean(1), reader.GetBoolean(2));
                }

                return used > 0 && !token.IsCancellationRequested ? buffer.AsSpan(0, used).ToArray() : null;

                void Visit(uint number, int depth, bool branchesOnly, bool followOverflow)
                {
                    if (used >= MaxBytes || depth >= leafDepth || token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (number == 0 || number > length / PageBytes || depth > 16 || !seen.Add(number))
                    {
                        throw new InvalidDataException();
                    }

                    var entry = buffer.AsSpan(used, EntryBytes);
                    var page = entry[sizeof(uint)..];
                    if (RandomAccess.Read(input, page, (number - 1L) * PageBytes) != PageBytes
                        || (number == 1 && BinaryPrimitives.ReadUInt16BigEndian(page[16..]) != PageBytes))
                    {
                        throw new InvalidDataException();
                    }

                    if (number == 1)
                    {
                        usablePageBytes = PageBytes - page[20];
                    }

                    var header = number == 1 ? page[100..] : page;
                    var kind = header[0];
                    if (branchesOnly && kind == TableLeaf)
                    {
                        leafDepth = depth;
                        return;
                    }

                    if (kind is not (IndexBranch or TableBranch or IndexLeaf or TableLeaf) || (branchesOnly && kind != TableBranch))
                    {
                        throw new InvalidDataException();
                    }

                    BinaryPrimitives.WriteUInt32LittleEndian(entry, number);
                    used += EntryBytes;
                    if (kind is IndexLeaf or TableLeaf)
                    {
                        if (followOverflow && kind == IndexLeaf)
                        {
                            CaptureIndexOverflow(page, header, isBranch: false);
                        }

                        return;
                    }

                    var count = BinaryPrimitives.ReadUInt16BigEndian(header[3..]);
                    if (12 + count * 2 > header.Length)
                    {
                        throw new InvalidDataException();
                    }

                    if (followOverflow && kind == IndexBranch)
                    {
                        CaptureIndexOverflow(page, header, isBranch: true);
                    }

                    for (var i = 0; i < count && depth + 1 < leafDepth && used < MaxBytes; i++)
                    {
                        var cell = BinaryPrimitives.ReadUInt16BigEndian(header[(12 + i * 2)..]);
                        if (cell > PageBytes - sizeof(uint))
                        {
                            throw new InvalidDataException();
                        }

                        Visit(BinaryPrimitives.ReadUInt32BigEndian(page[cell..]), depth + 1, branchesOnly, followOverflow);
                    }

                    Visit(BinaryPrimitives.ReadUInt32BigEndian(header[8..]), depth + 1, branchesOnly, followOverflow);
                }

                void CaptureIndexOverflow(ReadOnlySpan<byte> page, ReadOnlySpan<byte> header, bool isBranch)
                {
                    if (usablePageBytes <= 64)
                    {
                        return;
                    }

                    var cellOffsetBase = isBranch ? 12 : 8;
                    var count = BinaryPrimitives.ReadUInt16BigEndian(header[3..]);
                    if (cellOffsetBase + count * 2 > header.Length)
                    {
                        return;
                    }

                    var maxLocal = ((usablePageBytes - 12) * 64 / 255) - 23;
                    var minLocal = ((usablePageBytes - 12) * 32 / 255) - 23;
                    for (var i = 0; i < count && used < MaxBytes && !token.IsCancellationRequested; i++)
                    {
                        var cell = BinaryPrimitives.ReadUInt16BigEndian(header[(cellOffsetBase + i * 2)..]);
                        var pos = cell + (isBranch ? sizeof(uint) : 0);
                        if (!TryReadVarint(page, ref pos, out var payloadSize) || payloadSize <= (ulong)maxLocal)
                        {
                            continue;
                        }

                        var surplus = minLocal + (int)((payloadSize - (ulong)minLocal) % (ulong)(usablePageBytes - 4));
                        var localSize = surplus <= maxLocal ? surplus : minLocal;
                        var ovPos = pos + localSize;
                        if (ovPos < 0 || ovPos + sizeof(uint) > page.Length)
                        {
                            continue;
                        }

                        var nextPage = BinaryPrimitives.ReadUInt32BigEndian(page[ovPos..]);
                        var hops = 0;
                        while (nextPage != 0 && nextPage <= length / PageBytes && used < MaxBytes && hops++ < 64 && !token.IsCancellationRequested)
                        {
                            if (!seen.Add(nextPage))
                            {
                                break;
                            }

                            var ovEntry = buffer.AsSpan(used, EntryBytes);
                            var ovPage = ovEntry[sizeof(uint)..];
                            if (RandomAccess.Read(input, ovPage, (nextPage - 1L) * PageBytes) != PageBytes)
                            {
                                break;
                            }

                            BinaryPrimitives.WriteUInt32LittleEndian(ovEntry, nextPage);
                            used += EntryBytes;
                            nextPage = BinaryPrimitives.ReadUInt32BigEndian(ovPage);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> page, ref int pos, out ulong value)
    {
        value = 0;
        for (var i = 0; i < 8; i++)
        {
            if ((uint)pos >= (uint)page.Length)
            {
                return false;
            }

            var b = page[pos++];
            value = (value << 7) | (ulong)(b & 0x7FU);
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }

        if ((uint)pos >= (uint)page.Length)
        {
            return false;
        }

        value = (value << 8) | page[pos++];
        return true;
    }
}
