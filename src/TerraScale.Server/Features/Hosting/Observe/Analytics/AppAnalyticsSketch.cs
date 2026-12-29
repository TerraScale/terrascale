using System.Buffers.Binary;
using System.Numerics;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed class AppHyperLogLog
{
    public const int AppPrecision = 12;
    public const int DimPrecision = 10;
    private const byte SparseTag = 1;
    private const byte DenseTag = 2;

    private readonly int _precision;
    private readonly int _registerCount;
    private readonly int _sparseLimit;
    private Dictionary<ushort, byte>? _sparse;
    private byte[]? _dense;

    public AppHyperLogLog(int precision = AppPrecision)
    {
        if (precision is < 8 or > 14)
        {
            throw new ArgumentOutOfRangeException(nameof(precision));
        }

        _precision = precision;
        _registerCount = 1 << precision;
        _sparseLimit = _registerCount / 8;
        _sparse = [];
    }

    public bool IsEmpty => _dense is null && (_sparse is null || _sparse.Count == 0);

    public void Add(ulong hash)
    {
        if (hash == 0)
        {
            return;
        }

        var index = (int)(hash >> (64 - _precision));
        var remaining = (hash << _precision) | (1UL << (_precision - 1));
        var rho = (byte)(BitOperations.LeadingZeroCount(remaining) + 1);
        SetRegister(index, rho);
    }

    public void MergeFrom(AppHyperLogLog other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other._precision != _precision)
        {
            throw new ArgumentException("HyperLogLog precision mismatch.", nameof(other));
        }

        if (other.IsEmpty)
        {
            return;
        }

        if (other._dense is { } otherDense)
        {
            EnsureDense();
            var target = _dense!;
            for (var i = 0; i < target.Length; i++)
            {
                if (otherDense[i] > target[i])
                {
                    target[i] = otherDense[i];
                }
            }

            return;
        }

        if (other._sparse is { } otherSparse)
        {
            foreach (var (index, rho) in otherSparse)
            {
                SetRegister(index, rho);
            }
        }
    }

    public long Estimate()
    {
        if (IsEmpty)
        {
            return 0;
        }

        var m = _registerCount;
        double sum = 0;
        var zeros = 0;

        if (_dense is { } dense)
        {
            for (var i = 0; i < m; i++)
            {
                var v = dense[i];
                if (v == 0)
                {
                    zeros++;
                    sum += 1.0;
                }
                else
                {
                    sum += Math.Pow(2.0, -v);
                }
            }
        }
        else if (_sparse is { } sparse)
        {
            zeros = m - sparse.Count;
            sum = zeros;
            foreach (var v in sparse.Values)
            {
                sum += Math.Pow(2.0, -v);
            }
        }

        var alpha = m switch
        {
            16 => 0.673,
            32 => 0.697,
            64 => 0.709,
            _ => 0.7213 / (1.0 + (1.079 / m)),
        };

        var rawEstimate = alpha * m * m / sum;
        if (rawEstimate <= 2.5 * m && zeros > 0)
        {
            return (long)Math.Round(m * Math.Log((double)m / zeros));
        }

        return (long)Math.Round(rawEstimate);
    }

    public byte[] Encode()
    {
        if (IsEmpty)
        {
            return [];
        }

        if (_sparse is { } sparse)
        {
            var bytes = new byte[4 + (sparse.Count * 3)];
            bytes[0] = SparseTag;
            bytes[1] = (byte)_precision;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2, 2), (ushort)sparse.Count);
            var offset = 4;
            foreach (var (index, rho) in sparse)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), index);
                bytes[offset + 2] = rho;
                offset += 3;
            }

            return bytes;
        }

        var dense = _dense!;
        var outBytes = new byte[2 + dense.Length];
        outBytes[0] = DenseTag;
        outBytes[1] = (byte)_precision;
        dense.CopyTo(outBytes, 2);
        return outBytes;
    }

    public void MergeEncoded(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 2)
        {
            return;
        }

        var tag = blob[0];
        var precision = blob[1];
        if (precision != _precision)
        {
            return;
        }

        if (tag == SparseTag)
        {
            if (blob.Length < 4)
            {
                return;
            }

            var count = BinaryPrimitives.ReadUInt16LittleEndian(blob.Slice(2, 2));
            if (4 + (count * 3) > blob.Length)
            {
                return;
            }

            var offset = 4;
            for (var i = 0; i < count; i++)
            {
                var index = BinaryPrimitives.ReadUInt16LittleEndian(blob.Slice(offset, 2));
                var rho = blob[offset + 2];
                if (index < _registerCount && rho > 0)
                {
                    SetRegister(index, rho);
                }

                offset += 3;
            }

            return;
        }

        if (tag == DenseTag && blob.Length >= 2 + _registerCount)
        {
            EnsureDense();
            var target = _dense!;
            var src = blob.Slice(2, _registerCount);
            for (var i = 0; i < target.Length; i++)
            {
                if (src[i] > target[i])
                {
                    target[i] = src[i];
                }
            }
        }
    }

    private void SetRegister(int index, byte rho)
    {
        if (_dense is { } dense)
        {
            if (rho > dense[index])
            {
                dense[index] = rho;
            }

            return;
        }

        var sparse = _sparse!;
        var key = (ushort)index;
        if (sparse.TryGetValue(key, out var existing))
        {
            if (rho > existing)
            {
                sparse[key] = rho;
            }

            return;
        }

        sparse[key] = rho;
        if (sparse.Count > _sparseLimit)
        {
            EnsureDense();
        }
    }

    private void EnsureDense()
    {
        if (_dense is not null)
        {
            return;
        }

        var dense = new byte[_registerCount];
        if (_sparse is { } sparse)
        {
            foreach (var (index, rho) in sparse)
            {
                dense[index] = rho;
            }

            _sparse = null;
        }

        _dense = dense;
    }
}

internal sealed class AppVitalHistogram(double maxValue)
{
    public const int BucketCount = 128;
    public const double LcpMaxValue = 60_000.0;
    public const double InpMaxValue = 10_000.0;
    public const double ClsMaxValue = 10.0;

    private readonly double _maxValue = maxValue;
    private readonly long[] _counts = new long[BucketCount];

    public long TotalSamples { get; private set; }

    public bool IsEmpty => TotalSamples == 0;

    public void Record(double value)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            return;
        }

        var clamped = Math.Min(value, _maxValue);
        var idx = IndexFor(clamped);
        _counts[idx]++;
        TotalSamples++;
    }

    public void MergeFrom(AppVitalHistogram other)
    {
        ArgumentNullException.ThrowIfNull(other);
        for (var i = 0; i < BucketCount; i++)
        {
            _counts[i] += other._counts[i];
        }

        TotalSamples += other.TotalSamples;
    }

    public double? Percentile(double p)
    {
        if (TotalSamples == 0)
        {
            return null;
        }

        var target = (long)Math.Ceiling(TotalSamples * Math.Clamp(p, 0.0, 1.0));
        if (target < 1)
        {
            target = 1;
        }

        long seen = 0;
        for (var i = 0; i < BucketCount; i++)
        {
            seen += _counts[i];
            if (seen >= target)
            {
                return Math.Round(MidpointFor(i), _maxValue <= 10.0 ? 4 : 1);
            }
        }

        return _maxValue;
    }

    public byte[] EncodeSparse()
    {
        if (TotalSamples == 0)
        {
            return [];
        }

        var nonZero = 0;
        for (var i = 0; i < BucketCount; i++)
        {
            if (_counts[i] > 0)
            {
                nonZero++;
            }
        }

        var bytes = new byte[2 + (nonZero * 9)];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0, 2), (ushort)nonZero);
        var offset = 2;
        for (var i = 0; i < BucketCount; i++)
        {
            if (_counts[i] <= 0)
            {
                continue;
            }

            bytes[offset] = (byte)i;
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset + 1, 8), _counts[i]);
            offset += 9;
        }

        return bytes;
    }

    public void MergeEncoded(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 2)
        {
            return;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(blob.Slice(0, 2));
        if (2 + (count * 9) > blob.Length)
        {
            return;
        }

        var offset = 2;
        for (var i = 0; i < count; i++)
        {
            var idx = blob[offset];
            var value = BinaryPrimitives.ReadInt64LittleEndian(blob.Slice(offset + 1, 8));
            if (idx < BucketCount && value > 0)
            {
                _counts[idx] += value;
                TotalSamples += value;
            }

            offset += 9;
        }
    }

    private int IndexFor(double value)
    {
        if (value <= 0)
        {
            return 0;
        }

        var ratio = Math.Log(1.0 + (value / (_maxValue / 1000.0))) / Math.Log(1001.0);
        var idx = (int)(ratio * (BucketCount - 1));
        return Math.Clamp(idx, 0, BucketCount - 1);
    }

    private double MidpointFor(int index)
    {
        var scale = _maxValue / 1000.0;
        var logMax = Math.Log(1001.0);
        var low = index == 0 ? 0.0 : scale * (Math.Exp(((double)index / (BucketCount - 1)) * logMax) - 1.0);
        var high = scale * (Math.Exp(((double)(index + 1) / (BucketCount - 1)) * logMax) - 1.0);
        return (low + Math.Min(high, _maxValue)) * 0.5;
    }
}
