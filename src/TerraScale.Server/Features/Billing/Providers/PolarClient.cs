using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Features.Billing.Providers;

public sealed record PolarCheckoutOpened(string Id, string Url);

public readonly union PolarCheckoutOutcome(PolarCheckoutOpened, ProviderTransportError);

public sealed record PolarPortalOpened(string Url);

public readonly union PolarPortalOutcome(PolarPortalOpened, ProviderTransportError);

public sealed record PolarWebhookEvent(string WebhookId, string Type, DateTimeOffset Timestamp, JsonElement Data, JsonElement Raw);

public readonly union PolarWebhookVerifyOutcome(PolarWebhookEvent, ProviderWebhookInvalid);

public static class PolarClient
{
    public const string DefaultApiBase = "https://api.polar.sh";
    public const string SandboxApiBase = "https://sandbox-api.polar.sh";
    private const long SignatureToleranceSeconds = 300;
    private const string ApiVersion = "v1";

    public static async ValueTask<PolarCheckoutOutcome> CreateCheckoutAsync(
        HttpClient http,
        string apiBase,
        string accessToken,
        string productId,
        long? amountCents,
        string? currency,
        string? externalCustomerId,
        string? customerEmail,
        string? customerName,
        string successUrl,
        string returnUrl,
        IReadOnlyDictionary<string, string> metadata,
        bool allowLoopbackHttp,
        CancellationToken cancellationToken)
    {
        var endpoint = PaymentProviderIds.BuildApiUri(apiBase, $"{ApiVersion}/checkouts/");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["products"] = new[] { productId },
            ["success_url"] = successUrl,
            ["return_url"] = returnUrl,
            ["metadata"] = metadata,
        };
        if (amountCents is > 0 and var cents)
        {
            payload["amount"] = cents;
        }

        if (currency is { Length: > 0 } curr)
        {
            payload["currency"] = curr.ToLowerInvariant();
        }

        if (externalCustomerId is { Length: > 0 } extId)
        {
            payload["external_customer_id"] = extId;
        }

        if (customerEmail is { Length: > 0 } email)
        {
            payload["customer_email"] = email;
        }

        if (customerName is { Length: > 0 } name)
        {
            payload["customer_name"] = name;
        }

        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProviderTransportError($"Polar returned HTTP {(int)response.StatusCode}.");
            }

            using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProviderTransportError("Polar returned an empty checkout response.");
            }

            var root = doc.RootElement;
            var id = ReadString(root, "id");
            var url = ReadString(root, "url");
            if (id is not { Length: > 0 and <= 255 }
                || url is not { Length: > 0 }
                || !PaymentProviderIds.IsAllowedRedirectUrl(url, PaymentProviderIds.PolarCheckoutHosts, allowLoopbackHttp))
            {
                return new ProviderTransportError("Polar returned an invalid checkout URL.");
            }

            return new PolarCheckoutOpened(id, url);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new ProviderTransportError("Polar checkout request failed.");
        }
    }

    public static async ValueTask<PolarPortalOutcome> CreateCustomerSessionAsync(
        HttpClient http,
        string apiBase,
        string accessToken,
        string? polarCustomerId,
        string? externalCustomerId,
        bool allowLoopbackHttp,
        CancellationToken cancellationToken)
    {
        var endpoint = PaymentProviderIds.BuildApiUri(apiBase, $"{ApiVersion}/customer-sessions/");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var payload = polarCustomerId is { Length: > 0 } id
            ? (object)new { customer_id = id }
            : new { external_customer_id = externalCustomerId };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProviderTransportError($"Polar portal request returned HTTP {(int)response.StatusCode}.");
            }

            using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProviderTransportError("Polar returned an empty customer session.");
            }

            var url = ReadString(doc.RootElement, "customer_portal_url");
            if (url is not { Length: > 0 }
                || !PaymentProviderIds.IsAllowedRedirectUrl(url, PaymentProviderIds.PolarCheckoutHosts, allowLoopbackHttp))
            {
                return new ProviderTransportError("Polar returned an invalid portal URL.");
            }

            return new PolarPortalOpened(url);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new ProviderTransportError("Polar portal request failed.");
        }
    }

    public static PolarWebhookVerifyOutcome VerifyWebhook(
        IReadOnlyDictionary<string, string> headers,
        string rawBody,
        string webhookSecret,
        TimeProvider timeProvider)
    {
        if (!TryGetHeader(headers, "webhook-id", out var webhookId) || webhookId.Length > 256
            || !TryGetHeader(headers, "webhook-timestamp", out var timestampRaw)
            || !TryGetHeader(headers, "webhook-signature", out var signatureHeader) || signatureHeader.Length > 2048)
        {
            return new ProviderWebhookInvalid("Missing Standard Webhooks headers.");
        }

        if (!long.TryParse(timestampRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var tsSeconds))
        {
            return new ProviderWebhookInvalid("Invalid webhook-timestamp header.");
        }

        var nowSeconds = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (Math.Abs(nowSeconds - tsSeconds) > SignatureToleranceSeconds)
        {
            return new ProviderWebhookInvalid("Polar webhook timestamp is outside the allowed window.");
        }

        var signedContent = Encoding.UTF8.GetBytes($"{webhookId}.{timestampRaw}.{rawBody}");
        if (!VerifyStandardSignature(signedContent, webhookSecret, signatureHeader))
        {
            return new ProviderWebhookInvalid("Polar webhook signature verification failed.");
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProviderWebhookInvalid("Polar webhook payload must be a JSON object.");
            }

            var raw = doc.RootElement.Clone();
            var type = ReadString(raw, "type");
            if (type is not { Length: > 0 }
                || !raw.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
            {
                return new ProviderWebhookInvalid("Polar webhook payload is missing type or data.");
            }

            var timestamp = ReadDateTimeOffset(raw, "timestamp") ?? DateTimeOffset.FromUnixTimeSeconds(tsSeconds);
            return new PolarWebhookEvent(webhookId, type, timestamp, data, raw);
        }
        catch (JsonException)
        {
            return new ProviderWebhookInvalid("Polar webhook body is not valid JSON.");
        }
    }

    private static bool VerifyStandardSignature(byte[] signedContent, string secret, string signatureHeader)
    {
        var keys = CandidateKeys(secret);
        foreach (var token in signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!token.StartsWith("v1,", StringComparison.Ordinal))
            {
                continue;
            }

            byte[] provided;
            try
            {
                provided = Convert.FromBase64String(token[3..]);
            }
            catch (FormatException)
            {
                continue;
            }

            if (provided.Length != 32)
            {
                continue;
            }

            foreach (var key in keys)
            {
                var expected = HMACSHA256.HashData(key, signedContent);
                if (CryptographicOperations.FixedTimeEquals(expected, provided))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<byte[]> CandidateKeys(string secret)
    {
        var keys = new List<byte[]>(2);
        var trimmed = secret.StartsWith("polar_whs_", StringComparison.Ordinal) ? secret[10..]
            : secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..]
            : secret;
        try
        {
            var decoded = Convert.FromBase64String(trimmed);
            if (decoded.Length > 0)
            {
                keys.Add(decoded);
            }
        }
        catch (FormatException)
        {
        }

        keys.Add(Encoding.UTF8.GetBytes(secret));
        return keys;
    }

    private static bool TryGetHeader(IReadOnlyDictionary<string, string> headers, string name, out string value)
    {
        foreach (var pair in headers)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value.Trim();
                return value.Length > 0;
            }
        }

        value = string.Empty;
        return false;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
}
