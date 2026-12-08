using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Infrastructure.Mail;

public readonly record struct SealedMailBody(string KeyId, string Envelope);

public readonly record struct LegacyMailBody(string Text, string Html);

public readonly union MailOutboxBody(SealedMailBody, LegacyMailBody);

public readonly record struct OpenedMailBody(string Text, string Html);

public readonly record struct MailSealUnavailable(string Reason);

public readonly union MailSealOutcome(SealedMailBody, MailSealUnavailable);

public readonly union MailOpenOutcome(OpenedMailBody, MailSealUnavailable);

public sealed class MailSeal
{
    public const string KeyContext = "terrascale:mail-seal:v1";

    public const string KeyIdContext = "terrascale:mail-seal-id:v1";

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeyIdBytes = 8;

    private static readonly MailSealUnavailable NoKey =
        new("This node has no master key, so it cannot seal or open queued email. Set TS_MASTER_KEY or TS_MASTER_KEY_FILE.");

    private readonly byte[] _key;

    public MailSeal(ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.MasterKey is not { Length: > 0 } masterKey)
        {
            _key = [];
            return;
        }

        _key = HMACSHA256.HashData(masterKey, Encoding.UTF8.GetBytes(KeyContext));
        KeyId = Convert.ToHexStringLower(HMACSHA256.HashData(masterKey, Encoding.UTF8.GetBytes(KeyIdContext)).AsSpan(0, KeyIdBytes));
    }

    public string? KeyId { get; }

    public MailSealOutcome Seal(string entryId, string text, string html)
    {
        ArgumentNullException.ThrowIfNull(entryId);
        if (KeyId is not { } keyId)
        {
            return NoKey;
        }

        var plain = JsonSerializer.SerializeToUtf8Bytes(new SealedContent(text, html), ServerJson.Options);
        var buffer = new byte[NonceSize + TagSize + plain.Length];
        var nonce = buffer.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using (var aes = new AesGcm(_key, TagSize))
        {
            aes.Encrypt(nonce, plain, buffer.AsSpan(NonceSize + TagSize), buffer.AsSpan(NonceSize, TagSize), Encoding.UTF8.GetBytes(entryId));
        }

        CryptographicOperations.ZeroMemory(plain);
        return new SealedMailBody(keyId, CryptoService.Base64UrlEncode(buffer));
    }

    public MailOpenOutcome Open(string entryId, SealedMailBody body)
    {
        ArgumentNullException.ThrowIfNull(entryId);
        if (KeyId is not { } keyId)
        {
            return NoKey;
        }

        if (!string.Equals(body.KeyId, keyId, StringComparison.Ordinal))
        {
            return new MailSealUnavailable($"Queued email was sealed under master key '{body.KeyId}', not this node's key '{keyId}'.");
        }

        if (!CryptoService.TryBase64UrlDecode(body.Envelope, out var buffer) || buffer.Length < NonceSize + TagSize)
        {
            return new MailSealUnavailable("Queued email has no sealed body.");
        }

        var plain = new byte[buffer.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(buffer.AsSpan(0, NonceSize), buffer.AsSpan(NonceSize + TagSize), buffer.AsSpan(NonceSize, TagSize), plain, Encoding.UTF8.GetBytes(entryId));
            var content = JsonSerializer.Deserialize<SealedContent>(plain, ServerJson.Options);
            return content is { Text: not null, Html: not null }
                ? new OpenedMailBody(content.Text, content.Html)
                : new MailSealUnavailable("Queued email body is malformed.");
        }
        catch (CryptographicException)
        {
            return new MailSealUnavailable("Queued email failed authentication; it was altered or sealed for another entry.");
        }
        catch (JsonException)
        {
            return new MailSealUnavailable("Queued email body is malformed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private sealed record SealedContent(string Text, string Html);
}
