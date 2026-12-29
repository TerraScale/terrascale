using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace TerraScale;

public readonly record struct CausalBookmark(string OriginNode, long Seq, long Hlc)
{
    public const string HeaderName = "X-TerraScale-Bookmark";

    public const string StatusHeaderName = "X-TerraScale-Bookmark-Status";

    public static readonly TimeSpan DefaultForwardTtl = TimeSpan.FromSeconds(10);

    private const int MaxSafeDigits = 18;

    private const long TenToTheSixteenth = 10_000_000_000_000_000L;

    private const long TenToTheEighteenth = 1_000_000_000_000_000_000L;

    private const long MaxLead19 = 922L;

    private const long MaxLow19 = 3_372_036_854_775_807L;

    private const int OriginCacheSize = 64;

    private const int MaxCachedOriginLength = 128;

    private static readonly string?[] s_origins = new string?[OriginCacheSize];

    public string Format() => string.Create(CultureInfo.InvariantCulture, $"{OriginNode}:{Seq}:{Hlc}");

    public override string ToString() => Format();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsNewerThan(CausalBookmark other) => Hlc > other.Hlc || (Hlc == other.Hlc && Seq > other.Seq);

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static bool TryParse(string? raw, out CausalBookmark bookmark)
    {
        if (raw is null || raw.Length < 5)
        {
            bookmark = default;
            return false;
        }
        var len = raw.Length;
        ref var first = ref MemoryMarshal.GetReference(raw.AsSpan());
        if ((uint)(first - 33) <= 93u && (uint)(Unsafe.Add(ref first, len - 1) - 33) <= 93u)
        {
            if (Ssse3.IsSupported && Sse41.IsSupported && len >= 20
                && TryParseSixteenUnchecked(ref Unsafe.Add(ref first, len - 16), out var low16))
            {
                return TryParseWithTail16(ref first, len, low16, out bookmark);
            }
            return TryParseGeneral(raw.AsSpan(), out bookmark);
        }
        return TryParseSlow(raw, out bookmark);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static bool TryParseWithTail16(ref char first, int len, long low16, out CausalBookmark bookmark)
    {
        var pos = len - 16;
        long hlc = low16;
        var c0 = Unsafe.Add(ref first, pos - 1);
        if (c0 == ':')
        {
            pos--;
        }
        else
        {
            var d0 = (uint)(c0 - '0');
            if (d0 > 9 || pos < 4)
            {
                return TryParseGeneral(MemoryMarshal.CreateReadOnlySpan(ref first, len), out bookmark);
            }
            var c1 = Unsafe.Add(ref first, pos - 2);
            if (c1 == ':')
            {
                hlc = (d0 * TenToTheSixteenth) + low16;
                pos -= 2;
            }
            else
            {
                var d1 = (uint)(c1 - '0');
                if (d1 > 9 || pos < 5)
                {
                    return TryParseGeneral(MemoryMarshal.CreateReadOnlySpan(ref first, len), out bookmark);
                }
                var c2 = Unsafe.Add(ref first, pos - 3);
                if (c2 == ':')
                {
                    hlc = (((d1 * 10L) + d0) * TenToTheSixteenth) + low16;
                    pos -= 3;
                }
                else
                {
                    var d2 = (uint)(c2 - '0');
                    if (d2 > 9 || pos < 6)
                    {
                        return TryParseGeneral(MemoryMarshal.CreateReadOnlySpan(ref first, len), out bookmark);
                    }
                    var c3 = Unsafe.Add(ref first, pos - 4);
                    if (c3 != ':')
                    {
                        return TryParseGeneral(MemoryMarshal.CreateReadOnlySpan(ref first, len), out bookmark);
                    }
                    var lead = (d2 * 100L) + (d1 * 10L) + d0;
                    if (lead > MaxLead19 || (lead == MaxLead19 && low16 > MaxLow19))
                    {
                        bookmark = default;
                        return false;
                    }
                    hlc = (lead * TenToTheSixteenth) + low16;
                    pos -= 4;
                }
            }
        }

        if (pos <= 1 || !TryScanAndParseSeq(ref first, pos, out var seqSep, out var seq))
        {
            bookmark = default;
            return false;
        }
        bookmark = new CausalBookmark(OriginFast(ref first, seqSep), seq, hlc);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryScanAndParseSeq(ref char first, int seqEnd, out int seqSep, out long seq)
    {
        seq = 0;
        if (BitConverter.IsLittleEndian && seqEnd >= 6 && Unsafe.Add(ref first, seqEnd - 5) == ':')
        {
            var chunk = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref first, seqEnd - 4)));
            var high = chunk + 0x0050_0050_0050_0050UL;
            var over = chunk + 0x0046_0046_0046_0046UL;
            if ((chunk & 0xFF80_FF80_FF80_FF80UL) == 0 && (high & ~over & 0x0080_0080_0080_0080UL) == 0x0080_0080_0080_0080UL)
            {
                var digits = chunk - 0x0030_0030_0030_0030UL;
                var pairs = ((digits * 10) + (digits >> 16)) & 0x0000_FFFF_0000_FFFFUL;
                seq = (long)(((pairs * 100) + (pairs >> 32)) & 0xFFFF_FFFFUL);
                seqSep = seqEnd - 5;
                return true;
            }
        }
        return TryScanAndParseSeqSlow(ref first, seqEnd, out seqSep, out seq);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryScanAndParseSeqSlow(ref char first, int seqEnd, out int seqSep, out long seq)
    {
        var i = seqEnd - 1;
        while (i > 0 && Unsafe.Add(ref first, i) != ':')
        {
            i--;
        }
        seqSep = i;
        if (i <= 0)
        {
            seq = 0;
            return false;
        }
        return TryParseDigits(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref first, i + 1), seqEnd - i - 1), out seq);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryParseSlow(string raw, out CausalBookmark bookmark) =>
        TryParseGeneral(raw.AsSpan().Trim(), out bookmark);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool TryParseGeneral(ReadOnlySpan<char> text, out CausalBookmark bookmark)
    {
        bookmark = default;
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
        bookmark = new CausalBookmark(OriginFast(ref MemoryMarshal.GetReference(origin), origin.Length), seq, hlc);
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
            if (!TryParseSixteenUnchecked(ref MemoryMarshal.GetReference(text), out result))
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
                var quad = (long)(((pairs * 100) + (pairs >> 32)) & 0xFFFF_FFFFUL);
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
    private static bool TryParseSixteenUnchecked(ref char chars, out long value)
    {
        ref var ushorts = ref Unsafe.As<char, ushort>(ref chars);
        var zero = Vector128.Create((ushort)'0');
        var nine = Vector128.Create((ushort)9);
        var low = Vector128.LoadUnsafe(ref ushorts) - zero;
        var high = Vector128.LoadUnsafe(ref ushorts, 8) - zero;
        if (Vector128.GreaterThanAny(Vector128.Max(low, high), nine))
        {
            value = 0;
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

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static string OriginFast(ref char origin, int length)
    {
        if (length > MaxCachedOriginLength)
        {
            return MemoryMarshal.CreateReadOnlySpan(ref origin, length).ToString();
        }
        var slot = (int)(((uint)length * 31u)
            ^ ((uint)origin * 7u)
            ^ ((uint)Unsafe.Add(ref origin, length - 1) * 131u)
            ^ ((uint)Unsafe.Add(ref origin, length >> 1) * 17u)) & (OriginCacheSize - 1);
        var cached = Volatile.Read(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s_origins), slot));
        if (cached is not null && cached.Length == length && EqualsChars(ref origin, ref MemoryMarshal.GetReference(cached.AsSpan()), length))
        {
            return cached;
        }
        return StoreOrigin(ref origin, length, slot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EqualsChars(ref char a, ref char b, int charLen)
    {
        var byteLen = charLen * 2;
        ref var ba = ref Unsafe.As<char, byte>(ref a);
        ref var bb = ref Unsafe.As<char, byte>(ref b);
        if (byteLen >= 8 && byteLen <= 16)
        {
            return Unsafe.ReadUnaligned<ulong>(ref ba) == Unsafe.ReadUnaligned<ulong>(ref bb)
                && Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref ba, byteLen - 8))
                    == Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bb, byteLen - 8));
        }
        if (byteLen >= 4 && byteLen < 8)
        {
            return Unsafe.ReadUnaligned<uint>(ref ba) == Unsafe.ReadUnaligned<uint>(ref bb)
                && Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref ba, byteLen - 4))
                    == Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref bb, byteLen - 4));
        }
        return MemoryMarshal.CreateReadOnlySpan(ref a, charLen)
            .SequenceEqual(MemoryMarshal.CreateReadOnlySpan(ref b, charLen));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string StoreOrigin(ref char origin, int length, int slot)
    {
        var created = MemoryMarshal.CreateReadOnlySpan(ref origin, length).ToString();
        Volatile.Write(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s_origins), slot), created);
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
            if (Volatile.Read(ref _latest) is null && Volatile.Read(ref _pinned) is null)
            {
                return null;
            }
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
        if (Volatile.Read(ref _latest) is null && Volatile.Read(ref _pinned) is null)
        {
            return null;
        }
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

    public void Observe(string? raw, string? scope, TimeProvider? clock = null)
    {
        if (raw is null || !CausalBookmark.TryParse(raw, out var candidate))
        {
            return;
        }

        var nowMs = (clock ?? _timeProvider).GetUtcNow().ToUnixTimeMilliseconds();
        var expiresAtMs = _ttlMs > 0 ? nowMs + _ttlMs : 0L;
        var key = scope ?? string.Empty;
        BookmarkEntry? created = null;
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
                    created ??= new BookmarkEntry(candidate, raw);
                    _scoped[key] = new ScopedBookmark(created, expiresAtMs);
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

                created ??= new BookmarkEntry(candidate, raw);
                _scoped[key] = new ScopedBookmark(created, expiresAtMs);
            }

            var latestActive = _latest is not null && (_latestExpiresAtMs == 0 || nowMs < _latestExpiresAtMs);
            if (!latestActive || candidate.IsNewerThan(_latest!.Parsed))
            {
                created ??= new BookmarkEntry(candidate, raw);
                Volatile.Write(ref _latest, created);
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
            Volatile.Write(ref _pinned, entry);
            Volatile.Write(ref _latest, entry);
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
