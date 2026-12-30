using System.Buffers.Binary;
using System.Numerics;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed class ErrorDistinctSketch
{
    public const int Precision = 8;
    public const int RegisterCount = 1 << Precision;
    public const int ExactLimit = 32;
    private const double AlphaM = 0.7213 / (1.0 + (1.079 / RegisterCount));
    private const byte TagExact = 1;
    private const byte TagHll = 2;

    private readonly Lock _gate = new();
    private ulong[]? _exact;
    private int _exactCount;
    private byte[]? _registers;

    public bool IsEmpty
    {
        get
        {
            lock (_gate)
            {
                return _exactCount == 0 && _registers is null;
            }
        }
    }

    public void Add(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        AddHash(Hash64(value));
    }

    public void AddHash(ulong hash)
    {
        lock (_gate)
        {
            AddHashLocked(hash);
        }
    }

    public void MergeFrom(ReadOnlySpan<byte> encoded)
    {
        if (encoded.IsEmpty)
        {
            return;
        }

        lock (_gate)
        {
            var tag = encoded[0];
            if (tag == TagExact)
            {
                var count = (encoded.Length - 1) / 8;
                for (var i = 0; i < count; i++)
                {
                    var h = BinaryPrimitives.ReadUInt64LittleEndian(encoded.Slice(1 + (i * 8), 8));
                    AddHashLocked(h);
                }
            }
            else if (tag == TagHll && encoded.Length >= 1 + RegisterCount)
            {
                PromoteLocked();
                var regs = _registers!;
                var src = encoded.Slice(1, RegisterCount);
                for (var i = 0; i < RegisterCount; i++)
                {
                    if (src[i] > regs[i])
                    {
                        regs[i] = src[i];
                    }
                }
            }
        }
    }

    public byte[] Encode()
    {
        lock (_gate)
        {
            if (_registers is not null)
            {
                var output = new byte[1 + RegisterCount];
                output[0] = TagHll;
                Buffer.BlockCopy(_registers, 0, output, 1, RegisterCount);
                return output;
            }

            if (_exactCount == 0 || _exact is null)
            {
                return [];
            }

            var buf = new byte[1 + (_exactCount * 8)];
            buf[0] = TagExact;
            for (var i = 0; i < _exactCount; i++)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(1 + (i * 8), 8), _exact[i]);
            }

            return buf;
        }
    }

    public long Estimate()
    {
        lock (_gate)
        {
            if (_registers is null)
            {
                return _exactCount;
            }

            return EstimateRegisters(_registers);
        }
    }

    public static byte[] MergeEncoded(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.IsEmpty)
        {
            return b.IsEmpty ? [] : b.ToArray();
        }

        if (b.IsEmpty)
        {
            return a.ToArray();
        }

        var sketch = new ErrorDistinctSketch();
        sketch.MergeFrom(a);
        sketch.MergeFrom(b);
        return sketch.Encode();
    }

    public static long EstimateEncoded(ReadOnlySpan<byte> encoded)
    {
        if (encoded.IsEmpty)
        {
            return 0;
        }

        var tag = encoded[0];
        if (tag == TagExact)
        {
            return (encoded.Length - 1) / 8;
        }

        if (tag == TagHll && encoded.Length >= 1 + RegisterCount)
        {
            return EstimateRegisters(encoded.Slice(1, RegisterCount));
        }

        return 0;
    }

    public static ulong Hash64(string value)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            hash ^= (byte)(c & 0xFF);
            hash *= prime;
            if (c > 0xFF)
            {
                hash ^= (byte)(c >> 8);
                hash *= prime;
            }
        }

        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        hash ^= hash >> 33;
        hash *= 0xc4ceb9fe1a85ec53UL;
        hash ^= hash >> 33;
        return hash;
    }

    private void AddHashLocked(ulong hash)
    {
        if (_registers is not null)
        {
            InsertRegister(_registers, hash);
            return;
        }

        _exact ??= new ulong[ExactLimit];
        for (var i = 0; i < _exactCount; i++)
        {
            if (_exact[i] == hash)
            {
                return;
            }
        }

        if (_exactCount < ExactLimit)
        {
            _exact[_exactCount++] = hash;
            return;
        }

        PromoteLocked();
        InsertRegister(_registers!, hash);
    }

    private void PromoteLocked()
    {
        if (_registers is not null)
        {
            return;
        }

        var regs = new byte[RegisterCount];
        if (_exact is not null)
        {
            for (var i = 0; i < _exactCount; i++)
            {
                InsertRegister(regs, _exact[i]);
            }
        }

        _exact = null;
        _exactCount = 0;
        _registers = regs;
    }

    private static void InsertRegister(byte[] registers, ulong hash)
    {
        var idx = (int)(hash >> (64 - Precision));
        var w = (hash << Precision) | (1UL << (Precision - 1));
        var rho = (byte)(BitOperations.LeadingZeroCount(w) + 1);
        if (rho > registers[idx])
        {
            registers[idx] = rho;
        }
    }

    private static long EstimateRegisters(ReadOnlySpan<byte> registers)
    {
        var sum = 0.0;
        var zeros = 0;
        for (var i = 0; i < RegisterCount; i++)
        {
            var reg = registers[i];
            if (reg == 0)
            {
                zeros++;
            }

            sum += Math.Pow(2.0, -reg);
        }

        var raw = AlphaM * RegisterCount * RegisterCount / sum;
        if (raw <= 2.5 * RegisterCount && zeros > 0)
        {
            raw = RegisterCount * Math.Log((double)RegisterCount / zeros);
        }

        return Math.Max(0L, (long)Math.Round(raw, MidpointRounding.AwayFromZero));
    }
}
