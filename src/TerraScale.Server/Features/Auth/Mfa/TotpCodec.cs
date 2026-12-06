using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Features.Auth.Mfa;

public static class TotpCodec
{
    public const string Issuer = "TerraScale";
    public const int Digits = 6;
    public const int PeriodSeconds = 30;
    public const int SecretBytes = 20;
    public const int StepWindow = 1;
    public const int RecoveryCodeCount = 8;
    public const int RecoveryCodeLength = 8;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const string RecoveryAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int DigitsModulo = 1_000_000;

    public static byte[] GenerateSecret() => RandomNumberGenerator.GetBytes(SecretBytes);

    public static long TimeStep(DateTimeOffset now) => now.ToUnixTimeSeconds() / PeriodSeconds;

    public static bool IsTotpShape(string code) =>
        code.Length == Digits && code.All(char.IsAsciiDigit);

    [SuppressMessage("Security", "CA5350", Justification = "RFC 6238 TOTP interoperability with authenticator apps requires HMAC-SHA1; it is used as a keyed PRF, not for collision resistance.")]
    public static string ComputeCode(ReadOnlySpan<byte> secret, long step)
    {
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> mac = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secret, counter, mac);
        var offset = mac[^1] & 0x0F;
        var binary = ((mac[offset] & 0x7F) << 24)
            | (mac[offset + 1] << 16)
            | (mac[offset + 2] << 8)
            | mac[offset + 3];
        return (binary % DigitsModulo).ToString("D6", CultureInfo.InvariantCulture);
    }

    public static long? MatchStep(ReadOnlySpan<byte> secret, string code, long currentStep, long lastUsedStep)
    {
        if (!IsTotpShape(code))
        {
            return null;
        }

        var provided = Encoding.ASCII.GetBytes(code);
        long? matched = null;
        for (var delta = -StepWindow; delta <= StepWindow; delta++)
        {
            var step = currentStep + delta;
            var expected = Encoding.ASCII.GetBytes(ComputeCode(secret, step));
            var equal = CryptographicOperations.FixedTimeEquals(expected, provided);
            if (equal && step > lastUsedStep && matched is null)
            {
                matched = step;
            }
        }

        return matched;
    }

    public static string Base32Encode(ReadOnlySpan<byte> data)
    {
        var output = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var value in data)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                output.Append(Base32Alphabet[(buffer >> (bits - 5)) & 0x1F]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            output.Append(Base32Alphabet[(buffer << (5 - bits)) & 0x1F]);
        }

        return output.ToString();
    }

    public static bool TryBase32Decode(string input, out byte[] bytes)
    {
        var normalized = input.Replace(" ", string.Empty, StringComparison.Ordinal).TrimEnd('=').ToUpperInvariant();
        var output = new List<byte>(normalized.Length * 5 / 8);
        var buffer = 0;
        var bits = 0;
        foreach (var c in normalized)
        {
            var index = Base32Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (index < 0)
            {
                bytes = [];
                return false;
            }

            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }

        bytes = [.. output];
        return bytes.Length > 0;
    }

    public static string BuildOtpauthUri(string email, string base32Secret) =>
        $"otpauth://totp/{Issuer}:{Uri.EscapeDataString(email)}?secret={base32Secret}&issuer={Issuer}&digits={Digits}&period={PeriodSeconds}";

    public static string[] GenerateRecoveryCodes()
    {
        var codes = new string[RecoveryCodeCount];
        for (var i = 0; i < codes.Length; i++)
        {
            var chars = RandomNumberGenerator.GetItems<char>(RecoveryAlphabet, RecoveryCodeLength);
            codes[i] = $"{new string(chars, 0, RecoveryCodeLength / 2)}-{new string(chars, RecoveryCodeLength / 2, RecoveryCodeLength / 2)}";
        }

        return codes;
    }

    public static string? NormalizeRecoveryCode(string code)
    {
        var compact = new StringBuilder(RecoveryCodeLength);
        foreach (var c in code)
        {
            if (c is '-' or ' ')
            {
                continue;
            }

            var upper = char.ToUpperInvariant(c);
            if (!RecoveryAlphabet.Contains(upper, StringComparison.Ordinal) || compact.Length == RecoveryCodeLength)
            {
                return null;
            }

            compact.Append(upper);
        }

        return compact.Length == RecoveryCodeLength
            ? $"{compact.ToString(0, RecoveryCodeLength / 2)}-{compact.ToString(RecoveryCodeLength / 2, RecoveryCodeLength / 2)}"
            : null;
    }

    public static string HashChallengeToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
