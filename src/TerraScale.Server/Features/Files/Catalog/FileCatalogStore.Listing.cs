using System.Buffers.Text;
using System.Text;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const string KeyCursorPrefix = "k:";
    private const string PrefixCursorPrefix = "p:";
    private const int MaxCursorEncodedLength = 2048;

    public static string EncodeKeyCursor(string key) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(KeyCursorPrefix + key));

    public static string EncodePrefixCursor(string prefix) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(PrefixCursorPrefix + prefix));

    public static bool TryDecodeCursor(string? cursor, out string? key, out bool isPrefix)
    {
        if (cursor is not { Length: > 0 })
        {
            key = null;
            isPrefix = false;
            return true;
        }

        if (cursor.Length > MaxCursorEncodedLength || !Base64Url.IsValid(cursor))
        {
            key = null;
            isPrefix = false;
            return false;
        }

        var buffer = new byte[Base64Url.GetMaxDecodedLength(cursor.Length)];
        if (Base64Url.TryDecodeFromChars(cursor, buffer, out var written))
        {
            var decoded = Encoding.UTF8.GetString(buffer, 0, written);
            if (decoded.StartsWith(KeyCursorPrefix, StringComparison.Ordinal))
            {
                key = decoded[KeyCursorPrefix.Length..];
                isPrefix = false;
                return key.Length > 0;
            }

            if (decoded.StartsWith(PrefixCursorPrefix, StringComparison.Ordinal))
            {
                key = decoded[PrefixCursorPrefix.Length..];
                isPrefix = true;
                return key.Length > 0;
            }
        }

        key = null;
        isPrefix = false;
        return false;
    }

    public ValueTask<CatalogObjectPageOutcome> ListObjectsAsync(
        string bucketId,
        string? prefix,
        string? delimiter,
        int limit,
        string? afterKeyCursor,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = Math.Clamp(limit, 1, CursorPagination.MaxLimit);
        var normalizedPrefix = prefix ?? string.Empty;
        var prefixUpper = normalizedPrefix.Length > 0 ? ComputePrefixUpperBound(normalizedPrefix) : null;
        var cursorKey = ResolveCursorKey(afterKeyCursor, out var cursorIsPrefix);

        string? startKey;
        bool startInclusive;
        if (cursorKey is { Length: > 0 })
        {
            if (cursorIsPrefix)
            {
                var afterPrefix = ComputePrefixUpperBound(cursorKey);
                if (afterPrefix is null)
                {
                    return ValueTask.FromResult<CatalogObjectPageOutcome>(new FileObjectListPage([], [], null));
                }

                startKey = afterPrefix;
                startInclusive = true;
            }
            else
            {
                startKey = cursorKey;
                startInclusive = false;
            }

            if (normalizedPrefix.Length > 0 && CompareUtf8(startKey, normalizedPrefix) < 0)
            {
                startKey = normalizedPrefix;
                startInclusive = true;
            }
        }
        else if (normalizedPrefix.Length > 0)
        {
            startKey = normalizedPrefix;
            startInclusive = true;
        }
        else
        {
            startKey = null;
            startInclusive = true;
        }

        if (delimiter is not { Length: > 0 })
        {
            return ListObjectsFlatAsync(bucketId, startKey, startInclusive, prefixUpper, effectiveLimit, cancellationToken);
        }

        return ListObjectsDelimitedAsync(bucketId, normalizedPrefix, delimiter, startKey, startInclusive, prefixUpper, effectiveLimit, cancellationToken);
    }

    private ValueTask<CatalogObjectPageOutcome> ListObjectsFlatAsync(
        string bucketId,
        string? startKey,
        bool startInclusive,
        string? prefixUpper,
        int effectiveLimit,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogObjectPageOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = BuildObjectRangeCommand(conn, bucketId, startKey, startInclusive, prefixUpper, effectiveLimit + 1);
                var items = new List<FileObjectRecord>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    items.Add(ReadObject(reader));
                }

                string? nextCursor = null;
                if (items.Count > effectiveLimit)
                {
                    items.RemoveAt(items.Count - 1);
                    nextCursor = EncodeKeyCursor(items[^1].Key);
                }

                return new FileObjectListPage(items, [], nextCursor);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private ValueTask<CatalogObjectPageOutcome> ListObjectsDelimitedAsync(
        string bucketId,
        string normalizedPrefix,
        string delimiter,
        string? initialStartKey,
        bool initialStartInclusive,
        string? prefixUpper,
        int effectiveLimit,
        CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogObjectPageOutcome>(
            async (conn, ct) =>
            {
                var items = new List<FileObjectRecord>();
                var commonPrefixes = new List<string>();
                var seekKey = initialStartKey;
                var seekInclusive = initialStartInclusive;
                string? lastToken = null;
                var lastWasPrefix = false;
                var hasMore = false;

                while (true)
                {
                    var remaining = effectiveLimit - (items.Count + commonPrefixes.Count);
                    var batchLimit = remaining > 0 ? remaining + 1 : 1;
                    await using var cmd = BuildObjectRangeCommand(conn, bucketId, seekKey, seekInclusive, prefixUpper, batchLimit);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);

                    var rowsRead = 0;
                    var jumped = false;
                    while (await reader.ReadAsync(ct))
                    {
                        rowsRead++;
                        var key = reader.GetString(4);
                        if (items.Count + commonPrefixes.Count >= effectiveLimit)
                        {
                            hasMore = true;
                            break;
                        }

                        var delimIndex = key.IndexOf(delimiter, normalizedPrefix.Length, StringComparison.Ordinal);
                        if (delimIndex >= 0)
                        {
                            var commonPrefix = key[..(delimIndex + delimiter.Length)];
                            commonPrefixes.Add(commonPrefix);
                            lastToken = commonPrefix;
                            lastWasPrefix = true;
                            var nextAfterPrefix = ComputePrefixUpperBound(commonPrefix);
                            if (nextAfterPrefix is null)
                            {
                                seekKey = prefixUpper;
                                seekInclusive = true;
                                jumped = false;
                                rowsRead = 0;
                            }
                            else
                            {
                                seekKey = nextAfterPrefix;
                                seekInclusive = true;
                                jumped = true;
                            }

                            break;
                        }

                        var record = ReadObject(reader);
                        items.Add(record);
                        lastToken = record.Key;
                        lastWasPrefix = false;
                        seekKey = record.Key;
                        seekInclusive = false;
                    }

                    if (hasMore || rowsRead == 0 || (!jumped && rowsRead < batchLimit))
                    {
                        break;
                    }
                }

                string? nextCursor = null;
                if (hasMore && lastToken is not null)
                {
                    nextCursor = lastWasPrefix ? EncodePrefixCursor(lastToken) : EncodeKeyCursor(lastToken);
                }

                return new FileObjectListPage(items, commonPrefixes, nextCursor);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private static SqliteCommand BuildObjectRangeCommand(
        SqliteConnection conn,
        string bucketId,
        string? startKey,
        bool startInclusive,
        string? prefixUpper,
        int limit)
    {
        var cmd = conn.CreateCommand();
        var sb = new StringBuilder(SelectObjectColumns);
        sb.Append(" FROM objects o JOIN buckets b ON b.id = o.bucket_id JOIN blobs bl ON bl.blob_id = o.blob_id WHERE o.bucket_id = @bucketId AND NOT ");
        sb.Append(ObjectCoveredSql);
        cmd.Parameters.AddWithValue("@bucketId", bucketId);
        if (startKey is not null)
        {
            sb.Append(startInclusive ? " AND o.object_key >= @startKey" : " AND o.object_key > @startKey");
            cmd.Parameters.AddWithValue("@startKey", startKey);
        }

        if (prefixUpper is not null)
        {
            sb.Append(" AND o.object_key < @prefixUpper");
            cmd.Parameters.AddWithValue("@prefixUpper", prefixUpper);
        }

        sb.Append(" ORDER BY o.object_key ASC LIMIT @limit;");
        cmd.Parameters.AddWithValue("@limit", limit);
        cmd.CommandText = sb.ToString();
        return cmd;
    }

    private static string? ResolveCursorKey(string? cursor, out bool isPrefix)
    {
        if (cursor is not { Length: > 0 })
        {
            isPrefix = false;
            return null;
        }

        if (TryDecodeCursor(cursor, out var decoded, out isPrefix))
        {
            return decoded;
        }

        isPrefix = false;
        return cursor;
    }

    internal static string? ComputePrefixUpperBound(string prefix)
    {
        var runes = new List<Rune>(prefix.Length);
        foreach (var rune in prefix.EnumerateRunes())
        {
            runes.Add(rune);
        }

        Span<char> runeChars = stackalloc char[2];
        for (var i = runes.Count - 1; i >= 0; i--)
        {
            var value = runes[i].Value;
            if (value >= 0x10FFFF)
            {
                continue;
            }

            var nextValue = value + 1;
            if (nextValue == 0xD800)
            {
                nextValue = 0xE000;
            }

            var sb = new StringBuilder(prefix.Length);
            for (var j = 0; j < i; j++)
            {
                var written = runes[j].EncodeToUtf16(runeChars);
                sb.Append(runeChars[..written]);
            }

            var nextWritten = new Rune(nextValue).EncodeToUtf16(runeChars);
            sb.Append(runeChars[..nextWritten]);
            return sb.ToString();
        }

        return null;
    }

    private static int CompareUtf8(string left, string right) =>
        Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));
}
