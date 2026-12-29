using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Secrets;

public readonly record struct AppSecretAad(
    string ProjectId,
    string AppId,
    string Name,
    AppSecretKind Kind,
    long Version)
{
    public byte[] ToBytes()
    {
        var kind = AppSecretKinds.Format(Kind);
        var text = $"ts-app-secret:v1|{ProjectId.Length}:{ProjectId}|{AppId.Length}:{AppId}|{Name.Length}:{Name}|{kind}|{Version}";
        return Encoding.UTF8.GetBytes(text);
    }
}

public readonly record struct SealedAppSecret(string KeyId, string Ciphertext);

public readonly record struct AppSecretDecryptFailed(string Reason);

public readonly union AppSecretOpenOutcome(byte[], AppSecretDecryptFailed);

public sealed class AppSecretCipher : IDisposable
{
    public const int MaxPlainBytes = AppPlatformLimits.MaxSecretBytes;
    public const string ExtractSalt = "terrascale:app-secret:salt:v1";
    public const string KeyContext = "terrascale:app-secret:enc:v1";
    public const string KeyIdContext = "terrascale:app-secret:id:v1";

    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeyIdBytes = 8;

    private readonly Lock _lock = new();
    private readonly byte[] _key;
    private bool _disposed;

    public AppSecretCipher(byte[] masterKey)
    {
        ArgumentNullException.ThrowIfNull(masterKey);
        ArgumentOutOfRangeException.ThrowIfZero(masterKey.Length);
        var pseudoRandomKey = HKDF.Extract(HashAlgorithmName.SHA256, masterKey, Encoding.UTF8.GetBytes(ExtractSalt));
        byte[]? idBytes = null;
        try
        {
            _key = HKDF.Expand(HashAlgorithmName.SHA256, pseudoRandomKey, KeySize, Encoding.UTF8.GetBytes(KeyContext));
            idBytes = HKDF.Expand(HashAlgorithmName.SHA256, pseudoRandomKey, KeyIdBytes, Encoding.UTF8.GetBytes(KeyIdContext));
            KeyId = Convert.ToHexStringLower(idBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pseudoRandomKey);
            if (idBytes is not null)
            {
                CryptographicOperations.ZeroMemory(idBytes);
            }
        }
    }

    public string KeyId { get; }

    public SealedAppSecret Seal(ReadOnlySpan<byte> plaintext, AppSecretAad aad)
    {
        if (plaintext.Length is 0 or > MaxPlainBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(plaintext));
        }

        var buffer = new byte[NonceSize + TagSize + plaintext.Length];
        var nonce = buffer.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        var aadBytes = aad.ToBytes();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var aes = new AesGcm(_key, TagSize);
            aes.Encrypt(nonce, plaintext, buffer.AsSpan(NonceSize + TagSize), buffer.AsSpan(NonceSize, TagSize), aadBytes);
        }

        return new SealedAppSecret(KeyId, CryptoService.Base64UrlEncode(buffer));
    }

    public AppSecretOpenOutcome Open(SealedAppSecret sealedSecret, AppSecretAad aad)
    {
        if (!string.Equals(sealedSecret.KeyId, KeyId, StringComparison.Ordinal))
        {
            return new AppSecretDecryptFailed("unknown_key_id");
        }

        if (!CryptoService.TryBase64UrlDecode(sealedSecret.Ciphertext, out var buffer))
        {
            return new AppSecretDecryptFailed("malformed_envelope");
        }

        var plainLength = buffer.Length - NonceSize - TagSize;
        if (plainLength is <= 0 or > MaxPlainBytes)
        {
            return new AppSecretDecryptFailed("malformed_envelope");
        }

        var plain = new byte[plainLength];
        var aadBytes = aad.ToBytes();
        try
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                using var aes = new AesGcm(_key, TagSize);
                aes.Decrypt(
                    buffer.AsSpan(0, NonceSize),
                    buffer.AsSpan(NonceSize + TagSize),
                    buffer.AsSpan(NonceSize, TagSize),
                    plain,
                    aadBytes);
            }

            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            return new AppSecretDecryptFailed("auth_failed");
        }
        catch (ObjectDisposedException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CryptographicOperations.ZeroMemory(_key);
        }
    }
}
