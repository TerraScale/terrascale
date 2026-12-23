using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace TerraScale.Engine.Storage;

public static class FastUlid
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const long MaxTimestamp = 0x0000_FFFF_FFFF_FFFFL;

    private static ReadOnlySpan<byte> AlphabetAscii => "0123456789ABCDEFGHJKMNPQRSTVWXYZ"u8;

    [ThreadStatic]
    private static ThreadState? _threadState;

    [ThreadStatic]
    private static ThreadState? _requestIdState;

    internal static string NewString(DateTimeOffset timestamp) =>
        NewString(timestamp.ToUnixTimeMilliseconds());

    internal static string NewString(long unixTimeMilliseconds) =>
        NewString(_threadState ??= new ThreadState(), unixTimeMilliseconds);

    public static string NewRequestId(long unixTimeMilliseconds) =>
        NewString(_requestIdState ??= new ThreadState(), unixTimeMilliseconds);

    private static string NewString(ThreadState state, long unixTimeMilliseconds)
    {
        var ts = (ulong)Math.Clamp(unixTimeMilliseconds, 0L, MaxTimestamp);
        state.Next(ts, out var randHi, out var randLo);
        return string.Create(26, new UlidState(ts, randHi, randLo), Format);
    }

    internal static void WriteAscii(long unixTimeMs, Span<byte> dest)
    {
        if (dest.Length < 26)
        {
            throw new ArgumentException("Destination span must be at least 26 bytes.", nameof(dest));
        }

        var ts = (ulong)Math.Clamp(unixTimeMs, 0L, MaxTimestamp);
        var state = _threadState ??= new ThreadState();
        state.Next(ts, out var randHi, out var randLo);
        FormatAscii(dest, ts, randHi, randLo);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FormatAscii(Span<byte> dest, ulong t, ushort hi, ulong lo)
    {
        var alphabet = AlphabetAscii;

        dest[25] = alphabet[(int)lo & 31];
        dest[24] = alphabet[(int)(lo >> 5) & 31];
        dest[23] = alphabet[(int)(lo >> 10) & 31];
        dest[22] = alphabet[(int)(lo >> 15) & 31];
        dest[21] = alphabet[(int)(lo >> 20) & 31];
        dest[20] = alphabet[(int)(lo >> 25) & 31];
        dest[19] = alphabet[(int)(lo >> 30) & 31];
        dest[18] = alphabet[(int)(lo >> 35) & 31];
        dest[17] = alphabet[(int)(lo >> 40) & 31];
        dest[16] = alphabet[(int)(lo >> 45) & 31];
        dest[15] = alphabet[(int)(lo >> 50) & 31];
        dest[14] = alphabet[(int)(lo >> 55) & 31];
        dest[13] = alphabet[(((hi & 1) << 4) | (int)(lo >> 60)) & 31];
        dest[12] = alphabet[(hi >> 1) & 31];
        dest[11] = alphabet[(hi >> 6) & 31];
        dest[10] = alphabet[(hi >> 11) & 31];

        dest[9] = alphabet[(int)t & 31];
        dest[8] = alphabet[(int)(t >> 5) & 31];
        dest[7] = alphabet[(int)(t >> 10) & 31];
        dest[6] = alphabet[(int)(t >> 15) & 31];
        dest[5] = alphabet[(int)(t >> 20) & 31];
        dest[4] = alphabet[(int)(t >> 25) & 31];
        dest[3] = alphabet[(int)(t >> 30) & 31];
        dest[2] = alphabet[(int)(t >> 35) & 31];
        dest[1] = alphabet[(int)(t >> 40) & 31];
        dest[0] = alphabet[(int)(t >> 45) & 31];
    }

    private static void Format(Span<char> span, UlidState state)
    {
        if (span.Length < 26)
        {
            return;
        }

        var t = state.Timestamp;
        var hi = state.RandHi;
        var lo = state.RandLo;

        span[0] = Alphabet[(int)(t >> 45) & 31];
        span[1] = Alphabet[(int)(t >> 40) & 31];
        span[2] = Alphabet[(int)(t >> 35) & 31];
        span[3] = Alphabet[(int)(t >> 30) & 31];
        span[4] = Alphabet[(int)(t >> 25) & 31];
        span[5] = Alphabet[(int)(t >> 20) & 31];
        span[6] = Alphabet[(int)(t >> 15) & 31];
        span[7] = Alphabet[(int)(t >> 10) & 31];
        span[8] = Alphabet[(int)(t >> 5) & 31];
        span[9] = Alphabet[(int)t & 31];

        span[10] = Alphabet[(hi >> 11) & 31];
        span[11] = Alphabet[(hi >> 6) & 31];
        span[12] = Alphabet[(hi >> 1) & 31];
        span[13] = Alphabet[(((hi & 1) << 4) | (int)(lo >> 60)) & 31];
        span[14] = Alphabet[(int)(lo >> 55) & 31];
        span[15] = Alphabet[(int)(lo >> 50) & 31];
        span[16] = Alphabet[(int)(lo >> 45) & 31];
        span[17] = Alphabet[(int)(lo >> 40) & 31];
        span[18] = Alphabet[(int)(lo >> 35) & 31];
        span[19] = Alphabet[(int)(lo >> 30) & 31];
        span[20] = Alphabet[(int)(lo >> 25) & 31];
        span[21] = Alphabet[(int)(lo >> 20) & 31];
        span[22] = Alphabet[(int)(lo >> 15) & 31];
        span[23] = Alphabet[(int)(lo >> 10) & 31];
        span[24] = Alphabet[(int)(lo >> 5) & 31];
        span[25] = Alphabet[(int)lo & 31];
    }

    private readonly record struct UlidState(ulong Timestamp, ushort RandHi, ulong RandLo);

    private sealed class ThreadState
    {
        private ulong _lastMs = ulong.MaxValue;
        private ushort _randHi;
        private ulong _randLo;
        private ulong _xorShiftState;
        private ulong _splitMixState;

        public ThreadState()
        {
            Span<byte> seed = stackalloc byte[26];
            RandomNumberGenerator.Fill(seed);
            _randHi = BinaryPrimitives.ReadUInt16BigEndian(seed[..2]);
            _randLo = BinaryPrimitives.ReadUInt64BigEndian(seed[2..10]);
            _xorShiftState = BinaryPrimitives.ReadUInt64LittleEndian(seed[10..18]);
            _splitMixState = BinaryPrimitives.ReadUInt64LittleEndian(seed[18..26]);
            if (_xorShiftState == 0UL)
            {
                _xorShiftState = 0x9E3779B97F4A7C15UL;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Next(ulong ms, out ushort randHi, out ulong randLo)
        {
            if (ms == _lastMs)
            {
                var lo = unchecked(_randLo + 1UL);
                _randLo = lo;
                if (lo == 0UL)
                {
                    _randHi = unchecked((ushort)(_randHi + 1));
                }
            }
            else
            {
                var first = _lastMs == ulong.MaxValue;
                _lastMs = ms;
                if (!first)
                {
                    _randLo = NextXorShift64Star();
                    _randHi = (ushort)(NextSplitMix64() >> 48);
                }
            }

            randHi = _randHi;
            randLo = _randLo;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong NextXorShift64Star()
        {
            var x = _xorShiftState;
            x ^= x >> 12;
            x ^= x << 25;
            x ^= x >> 27;
            _xorShiftState = x;
            return unchecked(x * 0x2545F4914F6CDD1DUL);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong NextSplitMix64()
        {
            _splitMixState = unchecked(_splitMixState + 0x9E3779B97F4A7C15UL);
            var z = _splitMixState;
            z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
            z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
            return z ^ (z >> 31);
        }
    }
}
