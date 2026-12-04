using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed record WebhookSecret(string Value, string Prefix, string Encrypted);

public readonly record struct WebhookSecretUnavailable(string Reason);

public readonly union WebhookSecretOutcome(string, WebhookSecretUnavailable);

public sealed class WebhookSigner(CryptoService crypto)
{
    public const string SecretPrefix = "whsec_";

    public const int SecretBytes = 32;

    public const int VisiblePrefixLength = 12;

    public const string SignatureHeader = "X-TerraScale-Signature";

    public const string EventHeader = "X-TerraScale-Event";

    public const string DeliveryHeader = "X-TerraScale-Delivery";

    public const string UserAgent = "TerraScale-Webhooks/1.0";

    public WebhookSecret CreateSecret()
    {
        var value = SecretPrefix + CryptoService.Base64UrlEncode(RandomNumberGenerator.GetBytes(SecretBytes));
        return new WebhookSecret(value, PrefixOf(value), crypto.EncryptSecret(value));
    }

    public WebhookSecretOutcome Reveal(string encrypted)
    {
        var decrypted = crypto.DecryptSecret(encrypted);
        return decrypted switch
        {
            string secret => secret,
            SecretDecryptFailed failed => new WebhookSecretUnavailable(failed.Reason),
        };
    }

    public static string PrefixOf(string secret) =>
        secret.Length <= VisiblePrefixLength ? $"{secret}..." : $"{secret[..VisiblePrefixLength]}...";

    public static string Sign(string secret, string? previousSecret, long unixSeconds, ReadOnlySpan<byte> rawBody)
    {
        var current = Sign(secret, unixSeconds, rawBody);
        if (string.IsNullOrEmpty(previousSecret) || string.Equals(previousSecret, secret, StringComparison.Ordinal))
        {
            return current;
        }

        var previous = Sign(previousSecret, unixSeconds, rawBody);
        var marker = previous.IndexOf(",v1=", StringComparison.Ordinal);
        return marker < 0 ? current : current + previous[marker..];
    }

    public static string Sign(string secret, long unixSeconds, ReadOnlySpan<byte> rawBody)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var prefix = Encoding.UTF8.GetBytes(unixSeconds.ToString(CultureInfo.InvariantCulture) + ".");
        var message = new byte[prefix.Length + rawBody.Length];
        prefix.CopyTo(message, 0);
        rawBody.CopyTo(message.AsSpan(prefix.Length));
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message);
        return string.Create(CultureInfo.InvariantCulture, $"t={unixSeconds},v1={Convert.ToHexStringLower(mac)}");
    }
}
