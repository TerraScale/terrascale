using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace TerraScale.Sdk;

public readonly record struct CausalBookmark(string OriginNode, long Seq, long Hlc)
{
    public const string HeaderName = "X-TerraScale-Bookmark";

    public const string StatusHeaderName = "X-TerraScale-Bookmark-Status";

    public static readonly TimeSpan DefaultForwardTtl = TimeSpan.FromSeconds(10);

    private const int MaxSafeDigits = 18;

    private const long TenToTheEighteenth = 1_000_000_000_000_000_000L;

    private const int OriginCacheSize = 64;

    private const int MaxCachedOriginLength = 128;


    private static readonly string?[] s_origins = new string?[OriginCacheSize];

    public string Format() => string.Create(CultureInfo.InvariantCulture, $"{OriginNode}:{Seq}:{Hlc}");

    public override string ToString() => Format();

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool IsNewerThan(CausalBookmark other) => Hlc > other.Hlc || (Hlc == other.Hlc && Seq > other.Seq);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool TryParse(string? raw, out CausalBookmark bookmark)
    {
        bookmark = default;
        if (raw is null)
        {
            return false;
        }
        var text = raw.AsSpan().Trim();
        var hlcSeparator = text.LastIndexOf(':');
        if (hlcSeparator <= 0)
        {
            return false;
        }
        var seqSeparator = text[..hlcSeparator].LastIndexOf(':');
        if (seqSeparator <= 0)
        {
            return false;
        }
        var origin = text[..seqSeparator];
        if (origin.IsWhiteSpace()
            || !TryParseDigits(text[(seqSeparator + 1)..hlcSeparator], out var seq)
            || !TryParseDigits(text[(hlcSeparator + 1)..], out var hlc))
        {
            return false;
        }
        bookmark = new CausalBookmark(Origin(origin), seq, hlc);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseDigits(ReadOnlySpan<char> text, out long value)
    {
        value = 0;
        if (text.IsEmpty)
        {
            return false;
        }
        if (text[^1] == '\0')
        {
            return TryParseTrailingNul(text, out value);
        }
        return text.Length <= MaxSafeDigits ? TryParseSafe(text, out value) : TryParseWide(text, out value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseTrailingNul(ReadOnlySpan<char> text, out long value) =>
        TryParseDigits(text.TrimEnd('\0'), out value);

    private static bool TryParseWide(ReadOnlySpan<char> text, out long value)
    {
        value = 0;
        var extra = text.Length - (MaxSafeDigits + 1);
        if (extra > 0)
        {
            if (text[..extra].ContainsAnyExcept('0'))
            {
                return false;
            }
            text = text[extra..];
        }
        var lead = (uint)(text[0] - '0');
        if (lead > 9 || !TryParseSafe(text[1..], out var rest))
        {
            return false;
        }
        var head = lead * TenToTheEighteenth;
        if (rest > long.MaxValue - head)
        {
            return false;
        }
        value = head + rest;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseSafe(ReadOnlySpan<char> text, out long value)
    {
        value = 0;
        long result = 0;
        var i = 0;
        if (Ssse3.IsSupported && Sse41.IsSupported && text.Length >= 16)
        {
            if (!TryParseSixteen(MemoryMarshal.Cast<char, ushort>(text), out result))
            {
                return false;
            }
            i = 16;
        }
        if (BitConverter.IsLittleEndian)
        {
            var bytes = MemoryMarshal.AsBytes(text);
            for (; i + 4 <= text.Length; i += 4)
            {
                var chunk = MemoryMarshal.Read<ulong>(bytes[(i * sizeof(char))..]);
                var high = chunk + 0x0050_0050_0050_0050UL;
                var over = chunk + 0x0046_0046_0046_0046UL;
                if ((chunk & 0xFF80_FF80_FF80_FF80UL) != 0 || (high & ~over & 0x0080_0080_0080_0080UL) != 0x0080_0080_0080_0080UL)
                {
                    return false;
                }
                var digits = chunk - 0x0030_0030_0030_0030UL;
                var pairs = ((digits * 10) + (digits >> 16)) & 0x0000_FFFF_0000_FFFFUL;
                var quad = (long)((((pairs * 100) + (pairs >> 32)) & 0xFFFF_FFFFUL));
                result = (result * 10_000) + quad;
            }
        }
        for (; i < text.Length; i++)
        {
            var digit = (uint)(text[i] - '0');
            if (digit > 9)
            {
                return false;
            }
            result = (result * 10) + digit;
        }
        value = result;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseSixteen(ReadOnlySpan<ushort> chars, out long value)
    {
        value = 0;
        var zero = Vector128.Create((ushort)'0');
        var nine = Vector128.Create((ushort)9);
        var low = Vector128.Create(chars) - zero;
        var high = Vector128.Create(chars[8..]) - zero;
        if (Vector128.GreaterThanAny(low, nine) || Vector128.GreaterThanAny(high, nine))
        {
            return false;
        }
        var digits = Vector128.Narrow(low, high);
        var pairs = Ssse3.MultiplyAddAdjacent(digits, Vector128.Create((sbyte)10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1));
        var quads = Sse2.MultiplyAddAdjacent(pairs, Vector128.Create((short)100, 1, 100, 1, 100, 1, 100, 1));
        var packed = Sse41.PackUnsignedSaturate(quads, quads).AsInt16();
        var octets = Sse2.MultiplyAddAdjacent(packed, Vector128.Create((short)10000, 1, 10000, 1, 10000, 1, 10000, 1));
        value = (octets.GetElement(0) * 100_000_000L) + octets.GetElement(1);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static string Origin(ReadOnlySpan<char> origin)
    {
        if (origin.Length > MaxCachedOriginLength)
        {
            return origin.ToString();
        }
        var slot = (int)(((uint)origin.Length * 31u) ^ ((uint)origin[0] * 7u) ^ ((uint)origin[^1] * 131u) ^ ((uint)origin[origin.Length >> 1] * 17u)) & (OriginCacheSize - 1);
        var cached = Volatile.Read(ref s_origins[slot]);
        if (cached is not null && origin.SequenceEqual(cached))
        {
            return cached;
        }
        var created = origin.ToString();
        Volatile.Write(ref s_origins[slot], created);
        return created;
    }
}

internal sealed class BookmarkEntry(CausalBookmark parsed, string source)
{
    private string? _text;

    public CausalBookmark Parsed { get; } = parsed;

    public string Source { get; } = source;

    public string Text => _text ??= Parsed.Format();
}

internal sealed class BookmarkTracker
{
    private const int MaxScopedEntries = 1024;

    private readonly record struct ScopedBookmark(BookmarkEntry Entry, long ExpiresAtMs);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ScopedBookmark> _scoped = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private readonly long _ttlMs;
    private BookmarkEntry? _pinned;
    private BookmarkEntry? _latest;
    private long _latestExpiresAtMs;
    private string? _lastStatus;

    public BookmarkTracker(string? initial, TimeProvider? timeProvider = null, TimeSpan? ttl = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        var resolvedTtl = ttl ?? CausalBookmark.DefaultForwardTtl;
        _ttlMs = resolvedTtl > TimeSpan.Zero ? (long)resolvedTtl.TotalMilliseconds : 0L;
        Set(initial);
    }

    public string? Current
    {
        get
        {
            lock (_gate)
            {
                var pinned = _pinned;
                var latest = _latest;
                if (latest is null)
                {
                    return pinned?.Text;
                }

                if (_latestExpiresAtMs == 0 || _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() < _latestExpiresAtMs)
                {
                    return Newer(latest, pinned)?.Text;
                }

                _latest = pinned;
                _latestExpiresAtMs = 0;
                return pinned?.Text;
            }
        }
    }

    public string? LastStatus => Volatile.Read(ref _lastStatus);

    public string? CurrentFor(string? scope, TimeProvider? clock = null)
    {
        var nowMs = (clock ?? _timeProvider).GetUtcNow().ToUnixTimeMilliseconds();
        var key = scope ?? string.Empty;
        lock (_gate)
        {
            var scopedEntry = ActiveScopedLocked(key, nowMs);
            var globalEntry = key.Length > 0 ? ActiveScopedLocked(string.Empty, nowMs) : null;
            return Newer(Newer(scopedEntry, globalEntry), _pinned)?.Text;
        }
    }

    private BookmarkEntry? ActiveScopedLocked(string key, long nowMs)
    {
        if (!_scoped.TryGetValue(key, out var found))
        {
            return null;
        }

        if (found.ExpiresAtMs == 0 || nowMs < found.ExpiresAtMs)
        {
            return found.Entry;
        }

        _scoped.Remove(key);
        return null;
    }

    public void ObserveStatus(string? status)
    {
        if (status is { Length: > 0 })
        {
            Volatile.Write(ref _lastStatus, status);
        }
    }

    public void Observe(string? raw) => Observe(raw, null, null);

    public void Observe(string? raw, string? scope, TimeProvider? clock = null)
    {
        if (raw is null || !CausalBookmark.TryParse(raw, out var candidate))
        {
            return;
        }

        var nowMs = (clock ?? _timeProvider).GetUtcNow().ToUnixTimeMilliseconds();
        var expiresAtMs = _ttlMs > 0 ? nowMs + _ttlMs : 0L;
        var key = scope ?? string.Empty;
        var entry = new BookmarkEntry(candidate, raw);
        lock (_gate)
        {
            if (_scoped.TryGetValue(key, out var existing))
            {
                var active = existing.ExpiresAtMs == 0 || nowMs < existing.ExpiresAtMs;
                if (active && string.Equals(raw, existing.Entry.Source, StringComparison.Ordinal))
                {
                    _scoped[key] = new ScopedBookmark(existing.Entry, expiresAtMs);
                }
                else if (!active || candidate.IsNewerThan(existing.Entry.Parsed))
                {
                    _scoped[key] = new ScopedBookmark(entry, expiresAtMs);
                }
            }
            else
            {
                if (_scoped.Count >= MaxScopedEntries)
                {
                    PruneExpiredLocked(nowMs);
                    if (_scoped.Count >= MaxScopedEntries)
                    {
                        _scoped.Clear();
                    }
                }

                _scoped[key] = new ScopedBookmark(entry, expiresAtMs);
            }

            var latestActive = _latest is not null && (_latestExpiresAtMs == 0 || nowMs < _latestExpiresAtMs);
            if (!latestActive || candidate.IsNewerThan(_latest!.Parsed))
            {
                _latest = entry;
                _latestExpiresAtMs = expiresAtMs;
            }
            else if (string.Equals(raw, _latest.Source, StringComparison.Ordinal) && _latestExpiresAtMs != 0)
            {
                _latestExpiresAtMs = expiresAtMs;
            }
        }
    }

    public void Set(string? raw)
    {
        var entry = CausalBookmark.TryParse(raw, out var parsed) ? new BookmarkEntry(parsed, raw!) : null;
        lock (_gate)
        {
            _pinned = entry;
            _latest = entry;
            _latestExpiresAtMs = 0;
            if (entry is null)
            {
                _scoped.Clear();
            }
        }
    }

    private void PruneExpiredLocked(long nowMs)
    {
        List<string>? expired = null;
        foreach (var pair in _scoped)
        {
            if (pair.Value.ExpiresAtMs != 0 && nowMs >= pair.Value.ExpiresAtMs)
            {
                expired ??= [];
                expired.Add(pair.Key);
            }
        }

        if (expired is not null)
        {
            for (var i = 0; i < expired.Count; i++)
            {
                _scoped.Remove(expired[i]);
            }
        }
    }

    private static BookmarkEntry? Newer(BookmarkEntry? left, BookmarkEntry? right)
    {
        if (left is null)
        {
            return right;
        }

        return right is null || !right.Parsed.IsNewerThan(left.Parsed) ? left : right;
    }
}
