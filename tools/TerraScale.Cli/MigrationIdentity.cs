using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;

namespace TerraScale.Cli;

internal static class MigrationIdentity
{
    private const int MaxCollectionLength = 63;
    private const int MaxStemLength = 40;
    private const int HashHexLength = 16;
    private const string MissingIdPrefix = "__ts_row_";
    private const string NormalizedIdPrefix = "__ts_id_";
    internal const string SourceIdField = "source_id";

    internal static string DeriveCollectionName(string rawName)
    {
        var sb = new StringBuilder(Math.Min(rawName.Length + 2, MaxCollectionLength));
        var prevUnderscore = false;
        foreach (var ch in rawName)
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(ch);
                prevUnderscore = false;
            }
            else if (ch is >= 'A' and <= 'Z')
            {
                sb.Append((char)(ch + 32));
                prevUnderscore = false;
            }
            else if (sb.Length > 0 && !prevUnderscore)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }

        while (sb.Length > 0 && sb[^1] == '_')
        {
            sb.Length--;
        }

        if (sb.Length == 0)
        {
            sb.Append("c_");
            sb.Append(ShortHash(rawName, 8));
            return sb.ToString();
        }

        if (sb[0] is < 'a' or > 'z')
        {
            sb.Insert(0, "c_");
        }

        if (sb.Length <= MaxCollectionLength)
        {
            return sb.ToString();
        }

        var prefixLength = MaxCollectionLength - 9;
        while (prefixLength > 1 && sb[prefixLength - 1] == '_')
        {
            prefixLength--;
        }

        return string.Concat(sb.ToString(0, prefixLength), "_", ShortHash(rawName, 8));
    }

    internal static (string Id, bool Normalized) ResolveDocumentId(string rawId, bool allowMissingIds = false)
    {
        if (Identifiers.IsValidDocumentId(rawId)
            && !rawId.StartsWith(NormalizedIdPrefix, StringComparison.Ordinal)
            && !(allowMissingIds && rawId.StartsWith(MissingIdPrefix, StringComparison.Ordinal)))
        {
            return (rawId, false);
        }

        var stem = BuildIdStem(rawId);
        var hash = ShortHash($"id\0{rawId}", HashHexLength);
        return (stem.Length > 0 ? $"{NormalizedIdPrefix}{stem}_{hash}" : $"{NormalizedIdPrefix}{hash}", true);
    }

    internal static (string Id, bool Normalized) ResolveCompositeDocumentId(IReadOnlyList<string> parts, bool allowMissingIds)
    {
        if (parts.Count == 1)
        {
            return ResolveDocumentId(parts[0], allowMissingIds);
        }

        var canonical = new StringBuilder();
        var readable = new StringBuilder();
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            canonical.Append(part.Length.ToString(CultureInfo.InvariantCulture));
            canonical.Append(':');
            canonical.Append(part);
            canonical.Append(';');
            if (readable.Length < MaxStemLength)
            {
                if (readable.Length > 0)
                {
                    readable.Append('_');
                }
                AppendIdStemChars(readable, part, MaxStemLength);
            }
        }

        while (readable.Length > 0 && readable[^1] == '_')
        {
            readable.Length--;
        }

        var hash = ShortHash(canonical.ToString(), HashHexLength);
        var stem = readable.ToString();
        return (stem.Length > 0 ? $"{NormalizedIdPrefix}{stem}_{hash}" : $"{NormalizedIdPrefix}pk_{hash}", true);
    }

    internal static string RowFallbackId(long oneBasedRow, bool hasIdColumn) =>
        string.Create(CultureInfo.InvariantCulture, $"{(hasIdColumn ? MissingIdPrefix : "row_")}{oneBasedRow}");

    internal static string RowIdFallbackId(long rowId) =>
        rowId >= 0
            ? string.Create(CultureInfo.InvariantCulture, $"rowid_{rowId}")
            : string.Concat("rowid_n", rowId.ToString(CultureInfo.InvariantCulture).AsSpan(1));

    internal static bool HasUnpairedSurrogate(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return true;
                }
                i++;
            }
            else if (char.IsLowSurrogate(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildIdStem(string rawId)
    {
        var sb = new StringBuilder(Math.Min(rawId.Length, MaxStemLength));
        AppendIdStemChars(sb, rawId, MaxStemLength);
        while (sb.Length > 0 && sb[^1] == '_')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    private static void AppendIdStemChars(StringBuilder sb, string value, int maxLength)
    {
        var prevUnderscore = sb.Length > 0 && sb[^1] == '_';
        for (var i = 0; i < value.Length && sb.Length < maxLength; i++)
        {
            var ch = value[i];
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-')
            {
                sb.Append(ch);
                prevUnderscore = false;
            }
            else if (sb.Length > 0 && !prevUnderscore)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }
    }

    private static string ShortHash(string input, int hexChars)
    {
        Span<byte> hash = stackalloc byte[32];
        var maxBytes = Encoding.UTF8.GetMaxByteCount(input.Length);
        byte[]? rented = null;
        try
        {
            Span<byte> utf8 = maxBytes <= 512
                ? stackalloc byte[maxBytes]
                : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
            var written = Encoding.UTF8.GetBytes(input.AsSpan(), utf8);
            SHA256.HashData(utf8[..written], hash);
            return Convert.ToHexStringLower(hash)[..hexChars];
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
