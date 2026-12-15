using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace TerraScale.Hosting;

public sealed record AppAsset(string Path, ReadOnlyMemory<byte> Bytes)
{
    public string MediaType => AppAssets.MediaType(Path) ?? "application/octet-stream";
}

public sealed class AppAssetSet
{
    public static AppAssetSet None { get; } = new([]);

    private readonly Dictionary<string, AppAsset> _items;

    internal AppAssetSet(IReadOnlyList<AppAsset> items)
    {
        Items = items;
        _items = items.ToDictionary(item => item.Path, StringComparer.Ordinal);
        Bytes = items.Sum(item => (long)item.Bytes.Length);
    }

    public IReadOnlyList<AppAsset> Items { get; }

    public long Bytes { get; }

    public bool IsEmpty => Items.Count == 0;

    public AppAsset? Find(string path) => _items.GetValueOrDefault(path);
}

public static class AppAssets
{
    public const string SectionName = "terrascale:browser-assets";
    public const string Prefix = "/_assets";
    public const string Entry = "netwasm.browser.mjs";
    public const int MaxAssets = 512;
    public const int MaxPathLength = 160;
    public const int MaxSegmentLength = 64;
    public const int MaxDepth = 8;

    private const byte FormatVersion = 1;
    private static ReadOnlySpan<byte> Magic => "TSBA"u8;
    private static ReadOnlySpan<byte> Name => "terrascale:browser-assets"u8;
    private static readonly SearchValues<char> SegmentChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");
    private static readonly string[] Withheld = ["appsettings", "secret", "credential", "password", "private-key", "privatekey"];

    public static string Url(string version, string path)
    {
        if (!AppOrigins.IsValidVersion(version) || !IsValidPath(path))
        {
            throw new ArgumentException("Use a release version and a bundled browser asset path.");
        }

        return $"{Prefix}/{version}/{path}";
    }

    public static string? MediaType(string path) => Extension(path) switch
    {
        ".wasm" => "application/wasm",
        ".mjs" or ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".tz-info" or ".type-symbols" => "application/octet-stream",
        _ => null,
    };

    public static bool IsValidPath(string? path)
    {
        if (path is not { Length: > 0 and <= MaxPathLength } || MediaType(path) is null)
        {
            return false;
        }

        var depth = 0;
        foreach (var range in path.AsSpan().Split('/'))
        {
            var segment = path.AsSpan(range);
            if (++depth > MaxDepth || segment.Length is 0 or > MaxSegmentLength || segment[0] is '.' or '-'
                || segment.ContainsAnyExcept(SegmentChars) || segment.Contains("..", StringComparison.Ordinal))
            {
                return false;
            }
        }

        var name = path[(path.LastIndexOf('/') + 1)..];
        return !Withheld.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    public static AppAssetSet? Read(ReadOnlySpan<byte> component)
    {
        if (component.Length < 8 || !component.StartsWith("\0asm"u8))
        {
            return null;
        }

        var position = 8;
        var payload = (Start: -1, End: -1);
        while (position < component.Length)
        {
            var id = component[position++];
            if (!TryReadSize(component, ref position, out var size) || size > component.Length - position)
            {
                return null;
            }

            var end = position + size;
            if (id == 0)
            {
                var cursor = position;
                if (!TryReadSize(component, ref cursor, out var nameLength) || nameLength > end - cursor)
                {
                    return null;
                }
                if (component.Slice(cursor, nameLength).SequenceEqual(Name))
                {
                    if (payload.Start >= 0)
                    {
                        return null;
                    }
                    payload = (cursor + nameLength, end);
                }
            }
            position = end;
        }

        return payload.Start < 0 ? AppAssetSet.None : Parse(component[payload.Start..payload.End]);
    }

    public static AppBytesResult Embed(byte[] component, IReadOnlyCollection<KeyValuePair<string, byte[]>> files)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(files);
        if (Read(component) is not { IsEmpty: true })
        {
            return HostingError.Invalid("The component is malformed or already carries browser assets.");
        }
        if (files.Count is 0 or > MaxAssets)
        {
            return HostingError.Invalid($"Bundle between 1 and {MaxAssets} browser assets.");
        }

        var ordered = files.OrderBy(file => file.Key, StringComparer.Ordinal).ToArray();
        long total = Magic.Length + 3;
        for (var i = 0; i < ordered.Length; i++)
        {
            var (path, bytes) = ordered[i];
            if (!IsValidPath(path) || bytes is null || i > 0 && string.Equals(ordered[i - 1].Key, path, StringComparison.Ordinal))
            {
                return HostingError.Invalid($"Rename the browser asset '{path}'. Use letters, digits, dots, hyphens and underscores in a supported file type.");
            }
            total += 1 + path.Length + 4 + bytes.LongLength;
        }
        if (total + component.LongLength + Name.Length + 12 > HostingLimits.MaxComponentBytes)
        {
            return HostingError.Invalid($"The component and its browser assets must fit in {HostingLimits.MaxComponentBytes} bytes.");
        }

        var payload = new byte[total];
        var writer = payload.AsSpan();
        Magic.CopyTo(writer);
        writer[4] = FormatVersion;
        BinaryPrimitives.WriteUInt16LittleEndian(writer[5..], (ushort)ordered.Length);
        var offset = 7;
        foreach (var (path, bytes) in ordered)
        {
            writer[offset++] = (byte)path.Length;
            offset += Encoding.ASCII.GetBytes(path, writer[offset..]);
            BinaryPrimitives.WriteUInt32LittleEndian(writer[offset..], (uint)bytes.Length);
            offset += 4;
        }
        foreach (var (_, bytes) in ordered)
        {
            bytes.CopyTo(writer[offset..]);
            offset += bytes.Length;
        }

        var content = SizeLength(Name.Length) + Name.Length + payload.Length;
        var section = new byte[1 + SizeLength(content) + content];
        var position = 1;
        WriteSize(section, ref position, content);
        WriteSize(section, ref position, Name.Length);
        Name.CopyTo(section.AsSpan(position));
        payload.CopyTo(section.AsSpan(position + Name.Length));
        byte[] result = [.. component, .. section];
        return result.Length <= HostingLimits.MaxComponentBytes && Read(result) is { IsEmpty: false }
            ? result
            : HostingError.Invalid($"The component and its browser assets must fit in {HostingLimits.MaxComponentBytes} bytes.");
    }

    private static AppAssetSet? Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 7 || !payload.StartsWith(Magic) || payload[4] != FormatVersion)
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(payload[5..]);
        if (count is 0 or > MaxAssets)
        {
            return null;
        }

        var entries = new (string Path, int Length)[count];
        var position = 7;
        long data = 0;
        for (var i = 0; i < count; i++)
        {
            if (position >= payload.Length)
            {
                return null;
            }
            var length = payload[position++];
            if (length > payload.Length - position - 4 || payload.Slice(position, length).ContainsAnyExceptInRange((byte)0x21, (byte)0x7e))
            {
                return null;
            }
            var path = Encoding.ASCII.GetString(payload.Slice(position, length));
            position += length;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(payload[position..]);
            position += 4;
            if (!IsValidPath(path) || size > HostingLimits.MaxComponentBytes
                || i > 0 && string.CompareOrdinal(entries[i - 1].Path, path) >= 0)
            {
                return null;
            }
            entries[i] = (path, (int)size);
            data += size;
        }
        if (data != payload.Length - position)
        {
            return null;
        }

        var copy = payload[position..].ToArray();
        var items = new AppAsset[count];
        var offset = 0;
        for (var i = 0; i < count; i++)
        {
            items[i] = new AppAsset(entries[i].Path, copy.AsMemory(offset, entries[i].Length));
            offset += entries[i].Length;
        }
        return new AppAssetSet(items);
    }

    private static string Extension(string path)
    {
        var name = path.AsSpan(path.LastIndexOf('/') + 1);
        if (name.EndsWith(".tz-info", StringComparison.Ordinal))
        {
            return ".tz-info";
        }

        var dot = name.LastIndexOf('.');
        return dot <= 0 ? "" : name[dot..].ToString();
    }

    private static bool TryReadSize(ReadOnlySpan<byte> bytes, ref int position, out int value)
    {
        value = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            if (position >= bytes.Length)
            {
                return false;
            }

            var current = bytes[position++];
            if (shift == 28 && current > 0x07)
            {
                return false;
            }
            value |= (current & 0x7f) << shift;
            if ((current & 0x80) == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static int SizeLength(int value)
    {
        var length = 1;
        while ((value >>= 7) != 0)
        {
            length++;
        }

        return length;
    }

    private static void WriteSize(Span<byte> bytes, ref int position, int value)
    {
        do
        {
            var current = (byte)(value & 0x7f);
            value >>= 7;
            bytes[position++] = value == 0 ? current : (byte)(current | 0x80);
        }
        while (value != 0);
    }
}
