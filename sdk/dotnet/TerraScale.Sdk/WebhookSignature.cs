using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Sdk;

public readonly record struct WebhookSignatureVerified(long Timestamp, int MatchedSignatureIndex);

public readonly record struct WebhookSignatureRejected(string Reason, string Message);

public readonly union WebhookSignatureOutcome(WebhookSignatureVerified, WebhookSignatureRejected);

public static class WebhookSignatureRejections
{
    public const string MissingHeader = "missing_header";

    public const string MalformedHeader = "malformed_header";

    public const string TimestampOutOfTolerance = "timestamp_out_of_tolerance";

    public const string SignatureMismatch = "signature_mismatch";

    public const string MissingSecret = "missing_secret";
}

public static class WebhookSignature
{
    public const string HeaderName = "X-TerraScale-Signature";

    public const string EventHeaderName = "X-TerraScale-Event";

    public const string DeliveryHeaderName = "X-TerraScale-Delivery";

    public static TimeSpan DefaultTolerance { get; } = TimeSpan.FromMinutes(5);

    private const int Sha256HexLength = 64;

    public static WebhookSignatureOutcome Verify(
        string secret,
        string? signatureHeader,
        ReadOnlySpan<byte> payload,
        TimeSpan? tolerance = null,
        DateTimeOffset? now = null) =>
        Verify(secret, signatureHeader, payload, TimeProvider.System, tolerance, now);

    public static WebhookSignatureOutcome Verify(
        string secret,
        string? signatureHeader,
        ReadOnlySpan<byte> payload,
        TimeProvider timeProvider,
        TimeSpan? tolerance = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        var window = tolerance ?? DefaultTolerance;
        ArgumentOutOfRangeException.ThrowIfLessThan(window, TimeSpan.Zero, nameof(tolerance));
        if (string.IsNullOrEmpty(secret))
        {
            return new WebhookSignatureRejected(WebhookSignatureRejections.MissingSecret, "A webhook signing secret is required.");
        }
        if (string.IsNullOrWhiteSpace(signatureHeader))
        {
            return new WebhookSignatureRejected(WebhookSignatureRejections.MissingHeader, $"The {HeaderName} header is missing.");
        }

        long? timestamp = null;
        var signatures = new List<byte[]>(2);
        foreach (var part in signatureHeader.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }
            var key = part[..equals];
            var value = part[(equals + 1)..];
            if (key == "t" && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                timestamp = parsed;
            }
            else if (key == "v1" && value.Length == Sha256HexLength && TryHex(value) is { } bytes)
            {
                signatures.Add(bytes);
            }
        }
        if (timestamp is not { } signedAt || signatures.Count == 0)
        {
            return new WebhookSignatureRejected(WebhookSignatureRejections.MalformedHeader, $"The {HeaderName} header must look like 't=<unix>,v1=<hex>'.");
        }

        var current = (now ?? timeProvider.GetUtcNow()).ToUnixTimeSeconds();
        var delta = current >= signedAt ? (ulong)(current - signedAt) : (ulong)(signedAt - current);
        if (window > TimeSpan.Zero && delta > (ulong)(long)window.TotalSeconds)
        {
            return new WebhookSignatureRejected(
                WebhookSignatureRejections.TimestampOutOfTolerance,
                string.Create(CultureInfo.InvariantCulture, $"The signature timestamp {signedAt} is outside the {window.TotalSeconds:0}s tolerance."));
        }

        var expected = Compute(secret, signedAt, payload);
        for (var i = 0; i < signatures.Count; i++)
        {
            if (CryptographicOperations.FixedTimeEquals(expected, signatures[i]))
            {
                return new WebhookSignatureVerified(signedAt, i);
            }
        }
        return new WebhookSignatureRejected(WebhookSignatureRejections.SignatureMismatch, "No v1 signature matches the payload and secret.");
    }

    public static bool IsValid(string secret, string? signatureHeader, ReadOnlySpan<byte> payload, TimeSpan? tolerance = null) =>
        Verify(secret, signatureHeader, payload, tolerance) switch
        {
            WebhookSignatureVerified => true,
            WebhookSignatureRejected => false,
        };

    public static string Sign(string secret, long unixSeconds, ReadOnlySpan<byte> payload) =>
        string.Create(CultureInfo.InvariantCulture, $"t={unixSeconds},v1={Convert.ToHexStringLower(Compute(secret, unixSeconds, payload))}");

    private static byte[] Compute(string secret, long unixSeconds, ReadOnlySpan<byte> payload)
    {
        var prefix = Encoding.UTF8.GetBytes(unixSeconds.ToString(CultureInfo.InvariantCulture) + ".");
        var message = new byte[prefix.Length + payload.Length];
        prefix.CopyTo(message, 0);
        payload.CopyTo(message.AsSpan(prefix.Length));
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message);
    }

    private static byte[]? TryHex(string value)
    {
        var bytes = new byte[value.Length / 2];
        return Convert.FromHexString(value, bytes, out _, out var written) == System.Buffers.OperationStatus.Done && written == bytes.Length
            ? bytes
            : null;
    }
}
