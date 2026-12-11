using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Infrastructure.Mail;

public readonly record struct SealedMailBody(string KeyId, string Envelope);

public readonly record struct LegacyMailBody(string Text, string Html);

public readonly union MailOutboxBody(SealedMailBody, LegacyMailBody);

public readonly record struct OpenedMailBody(string Text, string Html, DateTimeOffset? ExpiresAt = null);

public readonly record struct MailUnopenable(string Reason);

public readonly union MailOpenOutcome(OpenedMailBody, MailUnopenable);

public sealed class MailSeal
{
    public const string KeyContext = "terrascale:mail-seal:v1";

    public const string KeyIdContext = "terrascale:mail-seal-id:v1";

    public const string ExtractSalt = "terrascale:mail-seal:hkdf-extract-salt:v1";

    private const int KeySize = 32;

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeyIdBytes = 8;

    private readonly byte[] _key;

    public MailSeal(byte[] masterKey)
    {
        ArgumentNullException.ThrowIfNull(masterKey);
        ArgumentOutOfRangeException.ThrowIfZero(masterKey.Length);
        var pseudoRandomKey = HKDF.Extract(HashAlgorithmName.SHA256, masterKey, Encoding.UTF8.GetBytes(ExtractSalt));
        _key = HKDF.Expand(HashAlgorithmName.SHA256, pseudoRandomKey, KeySize, Encoding.UTF8.GetBytes(KeyContext));
        KeyId = Convert.ToHexStringLower(HKDF.Expand(HashAlgorithmName.SHA256, pseudoRandomKey, KeyIdBytes, Encoding.UTF8.GetBytes(KeyIdContext)));
        CryptographicOperations.ZeroMemory(pseudoRandomKey);
    }

    public string KeyId { get; }

    public SealedMailBody Seal(string entryId, string text, string html, DateTimeOffset? expiresAt = null)
    {
        ArgumentNullException.ThrowIfNull(entryId);

        var plain = JsonSerializer.SerializeToUtf8Bytes(new SealedContent(text, html, expiresAt), ServerJson.Options);
        var buffer = new byte[NonceSize + TagSize + plain.Length];
        var nonce = buffer.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using (var aes = new AesGcm(_key, TagSize))
        {
            aes.Encrypt(nonce, plain, buffer.AsSpan(NonceSize + TagSize), buffer.AsSpan(NonceSize, TagSize), Encoding.UTF8.GetBytes(entryId));
        }

        CryptographicOperations.ZeroMemory(plain);
        return new SealedMailBody(KeyId, CryptoService.Base64UrlEncode(buffer));
    }

    public MailOpenOutcome Open(string entryId, SealedMailBody body)
    {
        ArgumentNullException.ThrowIfNull(entryId);
        if (!string.Equals(body.KeyId, KeyId, StringComparison.Ordinal))
        {
            return new MailUnopenable($"Queued email was sealed under master key '{body.KeyId}', not this node's key '{KeyId}'.");
        }

        if (!CryptoService.TryBase64UrlDecode(body.Envelope, out var buffer) || buffer.Length < NonceSize + TagSize)
        {
            return new MailUnopenable("Queued email has no sealed body.");
        }

        var plain = new byte[buffer.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(buffer.AsSpan(0, NonceSize), buffer.AsSpan(NonceSize + TagSize), buffer.AsSpan(NonceSize, TagSize), plain, Encoding.UTF8.GetBytes(entryId));
            var content = JsonSerializer.Deserialize<SealedContent>(plain, ServerJson.Options);
            return content is { Text: not null, Html: not null }
                ? new OpenedMailBody(content.Text, content.Html, content.ExpiresAt)
                : new MailUnopenable("Queued email body is malformed.");
        }
        catch (CryptographicException)
        {
            return new MailUnopenable("Queued email failed authentication; it was altered or sealed for another entry.");
        }
        catch (JsonException)
        {
            return new MailUnopenable("Queued email body is malformed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private sealed record SealedContent(string Text, string Html, DateTimeOffset? ExpiresAt = null);
}
