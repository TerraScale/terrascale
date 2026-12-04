using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Geralt;

namespace TerraScale.Server.Infrastructure;

public readonly record struct SecretDecryptFailed(string Reason);

public readonly union DecryptSecretOutcome(string, SecretDecryptFailed);

public sealed class CryptoService(ServerConfig config)
{
    public const string TokenHashContext = "terrascale:token-hash:v1";
    public const string SecretEncryptionContext = "terrascale:secret-enc:v1";
    public const string ConsentSigningContext = "terrascale:oauth-consent:v1";

    private const int ArgonIterations = 3;
    private const int ArgonMemoryBytes = 64 * 1024 * 1024;
    private const string ArgonPrefix = "$argon2id$";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[] _tokenHashKey = DeriveSubkey(config.MasterKey, TokenHashContext);
    private readonly byte[] _secretEncryptionKey = DeriveSubkey(config.MasterKey, SecretEncryptionContext);
    private readonly byte[] _consentSigningKey = DeriveSubkey(config.MasterKey, ConsentSigningContext);

    public string HashPassword(string password)
    {
        Span<char> hash = stackalloc char[Argon2id.HashSize];
        Argon2id.ComputeHash(hash, Encoding.UTF8.GetBytes(password), ArgonIterations, ArgonMemoryBytes);
        return new string(hash.TrimEnd('\0'));
    }

    public bool VerifyPassword(string hash, string password)
    {
        if (password.Length == 0 || hash.Length > Argon2id.HashSize || !hash.StartsWith(ArgonPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        Span<char> padded = stackalloc char[Argon2id.HashSize];
        padded.Clear();
        hash.CopyTo(padded);
        return Argon2id.VerifyHash(padded, Encoding.UTF8.GetBytes(password));
    }

    public string GenerateSecretToken(string prefix)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return $"{prefix}_{Convert.ToHexStringLower(bytes)}";
    }

    public string HashToken(string token) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_tokenHashKey, Encoding.UTF8.GetBytes(token)));

    public string LegacyHashToken(string token) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(config.MasterKey, Encoding.UTF8.GetBytes(token)));

    public byte[] SignConsent(ReadOnlySpan<byte> payload) => HMACSHA256.HashData(_consentSigningKey, payload);

    public bool VerifyConsentSignature(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature) =>
        signature.Length == HMACSHA256.HashSizeInBytes
        && CryptographicOperations.FixedTimeEquals(SignConsent(payload), signature);

    public string GenerateUrlSafeToken(int byteLength = 32)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(byteLength, 16);
        return Base64UrlEncode(RandomNumberGenerator.GetBytes(byteLength));
    }

    public string EncryptSecret(string plaintext)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var buffer = new byte[NonceSize + TagSize + plainBytes.Length];
        var nonce = buffer.AsSpan(0, NonceSize);
        var tag = buffer.AsSpan(NonceSize, TagSize);
        var cipher = buffer.AsSpan(NonceSize + TagSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_secretEncryptionKey, TagSize);
        aes.Encrypt(nonce, plainBytes, cipher, tag);
        return Base64UrlEncode(buffer);
    }

    public DecryptSecretOutcome DecryptSecret(string encoded)
    {
        if (!TryBase64UrlDecode(encoded, out var buffer))
        {
            return new SecretDecryptFailed("Encrypted secret is not valid base64url.");
        }

        if (buffer.Length < NonceSize + TagSize)
        {
            return new SecretDecryptFailed("Encrypted secret is too short.");
        }

        var nonce = buffer.AsSpan(0, NonceSize);
        var tag = buffer.AsSpan(NonceSize, TagSize);
        var cipher = buffer.AsSpan(NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        if (!TryDecrypt(_secretEncryptionKey, nonce, cipher, tag, plain) && !TryDecrypt(config.MasterKey, nonce, cipher, tag, plain))
        {
            return new SecretDecryptFailed("Encrypted secret failed authentication.");
        }

        return Utf8.IsValid(plain)
            ? Encoding.UTF8.GetString(plain)
            : new SecretDecryptFailed("Encrypted secret is not valid UTF-8.");
    }

    private static bool TryDecrypt(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> tag, Span<byte> plain)
    {
        using var aes = new AesGcm(key, TagSize);
        try
        {
            aes.Decrypt(nonce, cipher, tag, plain);
            return true;
        }
        catch (CryptographicException)
        {
            plain.Clear();
            return false;
        }
    }

    private static byte[] DeriveSubkey(byte[] masterKey, string context) =>
        HMACSHA256.HashData(masterKey, Encoding.UTF8.GetBytes(context));

    public static string Base64UrlEncode(ReadOnlySpan<byte> data) => Base64Url.EncodeToString(data);

    public static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        if (!Base64Url.IsValid(input, out var decodedLength))
        {
            bytes = [];
            return false;
        }

        var buffer = new byte[decodedLength];
        if (!Base64Url.TryDecodeFromChars(input, buffer, out var written))
        {
            bytes = [];
            return false;
        }

        bytes = written == buffer.Length ? buffer : buffer[..written];
        return true;
    }

    public static bool VerifyPkceS256(string codeVerifier, string codeChallenge)
    {
        if (codeVerifier.Length is < 43 or > 128 || codeChallenge.Length == 0)
        {
            return false;
        }

        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        var expected = Encoding.ASCII.GetBytes(Base64UrlEncode(digest));
        var actual = Encoding.ASCII.GetBytes(codeChallenge);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public static string ComputeSha256Hex(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
