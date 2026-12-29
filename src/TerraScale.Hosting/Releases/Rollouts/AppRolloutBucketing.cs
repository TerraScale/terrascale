using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Hosting;

public static class AppRolloutBucketing
{
    public const int BucketCount = 10_000;

    public static int BucketFor(AppKey key, string salt, string visitor)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(salt);
        ArgumentNullException.ThrowIfNull(visitor);

        var appId = key.Id;
        var maxBytes = Encoding.UTF8.GetMaxByteCount(appId.Length)
            + Encoding.UTF8.GetMaxByteCount(salt.Length)
            + Encoding.UTF8.GetMaxByteCount(visitor.Length)
            + 2;

        byte[]? rented = null;
        var buffer = maxBytes <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes)).AsSpan(0, maxBytes);

        try
        {
            var offset = Encoding.UTF8.GetBytes(appId.AsSpan(), buffer);
            buffer[offset++] = 0;
            offset += Encoding.UTF8.GetBytes(salt.AsSpan(), buffer[offset..]);
            buffer[offset++] = 0;
            offset += Encoding.UTF8.GetBytes(visitor.AsSpan(), buffer[offset..]);

            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(buffer[..offset], hash);
            var value = BitConverter.ToUInt64(hash);
            return (int)(value % BucketCount);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public static bool IsInCandidate(AppKey key, string salt, string visitor, int percentage)
    {
        if (percentage <= 0 || string.IsNullOrWhiteSpace(visitor))
        {
            return false;
        }

        if (percentage >= 100)
        {
            return true;
        }

        return BucketFor(key, salt, visitor) < percentage * 100;
    }

    public static string NewSalt() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}
