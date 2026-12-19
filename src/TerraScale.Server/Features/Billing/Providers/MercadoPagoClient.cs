using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Features.Billing.Providers;

public sealed record MercadoPagoPreferenceOpened(string Id, string Url);

public readonly union MercadoPagoPreferenceOutcome(MercadoPagoPreferenceOpened, ProviderTransportError);

public sealed record MercadoPagoPaymentDetails(
    string Id,
    string Status,
    string ExternalReference,
    string CurrencyId,
    long AmountCents,
    DateTimeOffset? DateApproved);

public readonly union MercadoPagoPaymentOutcome(MercadoPagoPaymentDetails, ProviderTransportError);

public sealed record MercadoPagoWebhookNotice(string PaymentId, string Action);

public readonly union MercadoPagoWebhookVerifyOutcome(MercadoPagoWebhookNotice, ProviderWebhookIgnored, ProviderWebhookInvalid);

public static class MercadoPagoClient
{
    public const string DefaultApiBase = "https://api.mercadopago.com";
    private const long SignatureToleranceSeconds = 300;
    private const string ApiVersion = "v1";

    public static async ValueTask<MercadoPagoPreferenceOutcome> CreatePreferenceAsync(
        HttpClient http,
        string apiBase,
        string accessToken,
        bool sandbox,
        string externalReference,
        string title,
        long amountCents,
        string currency,
        string successUrl,
        string cancelUrl,
        string webhookUrl,
        string idempotencyKey,
        bool allowLoopbackHttp,
        CancellationToken cancellationToken)
    {
        var endpoint = PaymentProviderIds.BuildApiUri(apiBase, "checkout/preferences");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("X-Idempotency-Key", idempotencyKey);
        var body = JsonSerializer.Serialize(new
        {
            items = new[]
            {
                new
                {
                    title,
                    quantity = 1,
                    unit_price = Math.Round(amountCents / 100m, 2, MidpointRounding.AwayFromZero),
                    currency_id = currency.ToUpperInvariant(),
                },
            },
            external_reference = externalReference,
            back_urls = new
            {
                success = successUrl,
                failure = cancelUrl,
                pending = successUrl,
            },
            auto_return = "approved",
            notification_url = webhookUrl,
        });
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProviderTransportError($"Mercado Pago returned HTTP {(int)response.StatusCode}.");
            }

            using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProviderTransportError("Mercado Pago returned an empty checkout preference.");
            }

            var root = doc.RootElement;
            var id = ReadString(root, "id");
            var url = sandbox
                ? ReadString(root, "sandbox_init_point") ?? ReadString(root, "init_point")
                : ReadString(root, "init_point");
            if (id is not { Length: > 0 and <= 255 }
                || url is not { Length: > 0 }
                || !PaymentProviderIds.IsAllowedRedirectUrl(url, PaymentProviderIds.MercadoPagoCheckoutHosts, allowLoopbackHttp))
            {
                return new ProviderTransportError("Mercado Pago returned an invalid checkout preference.");
            }

            return new MercadoPagoPreferenceOpened(id, url);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new ProviderTransportError("Mercado Pago checkout request failed.");
        }
    }

    public static async ValueTask<MercadoPagoPaymentOutcome> GetPaymentAsync(
        HttpClient http,
        string apiBase,
        string accessToken,
        string paymentId,
        CancellationToken cancellationToken)
    {
        var endpoint = PaymentProviderIds.BuildApiUri(apiBase, $"{ApiVersion}/payments/{Uri.EscapeDataString(paymentId)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProviderTransportError($"Mercado Pago payment lookup returned HTTP {(int)response.StatusCode}.");
            }

            using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProviderTransportError("Mercado Pago payment lookup returned an empty response.");
            }

            var root = doc.RootElement;
            var id = ReadStringOrNumber(root, "id") ?? paymentId;
            var status = ReadString(root, "status") ?? string.Empty;
            var externalReference = ReadString(root, "external_reference") ?? string.Empty;
            var currencyId = (ReadString(root, "currency_id") ?? string.Empty).ToLowerInvariant();
            var amountCents = ReadAmountCents(root, "transaction_amount");
            var dateApproved = ReadDateTimeOffset(root, "date_approved") ?? ReadDateTimeOffset(root, "date_last_updated");
            if (amountCents is not >= 1)
            {
                return new ProviderTransportError("Mercado Pago payment lookup returned an invalid amount.");
            }

            return new MercadoPagoPaymentDetails(id, status, externalReference, currencyId, amountCents.Value, dateApproved);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new ProviderTransportError("Mercado Pago payment lookup failed.");
        }
    }

    public static MercadoPagoWebhookVerifyOutcome VerifyWebhook(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> query,
        string rawBody,
        string webhookSecret,
        TimeProvider timeProvider)
    {
        if (!TryGetHeader(headers, "x-signature", out var signatureHeader) || signatureHeader.Length is 0 or > 1024)
        {
            return new ProviderWebhookInvalid("Missing or invalid x-signature header.");
        }

        if (!ParseSignatureHeader(signatureHeader, out var tsRaw, out var v1))
        {
            return new ProviderWebhookInvalid("Malformed Mercado Pago x-signature header.");
        }

        if (!TryParseTimestampSeconds(tsRaw, out var tsSeconds))
        {
            return new ProviderWebhookInvalid("Invalid Mercado Pago signature timestamp.");
        }

        var nowSeconds = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (Math.Abs(nowSeconds - tsSeconds) > SignatureToleranceSeconds)
        {
            return new ProviderWebhookInvalid("Mercado Pago webhook timestamp is outside the allowed window.");
        }

        var (bodyType, bodyAction, bodyDataId) = ParseBody(rawBody);
        var queryDataId = query.TryGetValue("data.id", out var qd) && qd.Length > 0 ? qd
            : query.TryGetValue("id", out var qi) && qi.Length > 0 ? qi
            : null;
        var dataId = queryDataId ?? bodyDataId;
        TryGetHeader(headers, "x-request-id", out var requestId);
        var manifest = BuildManifest(dataId, requestId, tsRaw);
        if (!VerifyHmacHex(manifest, webhookSecret, v1))
        {
            return new ProviderWebhookInvalid("Mercado Pago webhook signature verification failed.");
        }

        var topic = query.TryGetValue("type", out var qt) && qt.Length > 0 ? qt
            : query.TryGetValue("topic", out var qtop) && qtop.Length > 0 ? qtop
            : bodyType;
        if (!string.Equals(topic, "payment", StringComparison.OrdinalIgnoreCase) && !bodyAction.StartsWith("payment.", StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderWebhookIgnored();
        }

        if (dataId is not { Length: > 0 and <= 128 })
        {
            return new ProviderWebhookInvalid("Mercado Pago payment webhook is missing data.id.");
        }

        return new MercadoPagoWebhookNotice(dataId, bodyAction.Length > 0 ? bodyAction : "payment.updated");
    }

    private static string BuildManifest(string? dataId, string? requestId, string ts)
    {
        var sb = new StringBuilder();
        if (dataId is { Length: > 0 })
        {
            sb.Append("id:").Append(dataId.ToLowerInvariant()).Append(';');
        }

        if (requestId is { Length: > 0 })
        {
            sb.Append("request-id:").Append(requestId).Append(';');
        }

        sb.Append("ts:").Append(ts).Append(';');
        return sb.ToString();
    }

    private static bool VerifyHmacHex(string manifest, string secret, string providedHex)
    {
        byte[] provided;
        try
        {
            provided = Convert.FromHexString(providedHex);
        }
        catch (FormatException)
        {
            return false;
        }

        if (provided.Length != 32)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(manifest));
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    private static bool ParseSignatureHeader(string header, out string ts, out string v1)
    {
        ts = string.Empty;
        v1 = string.Empty;
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0 || idx == part.Length - 1)
            {
                continue;
            }

            var key = part[..idx].Trim();
            var value = part[(idx + 1)..].Trim();
            if (key.Equals("ts", StringComparison.OrdinalIgnoreCase))
            {
                ts = value;
            }
            else if (key.Equals("v1", StringComparison.OrdinalIgnoreCase))
            {
                v1 = value;
            }
        }

        return ts.Length > 0 && v1.Length == 64;
    }

    private static bool TryParseTimestampSeconds(string raw, out long seconds)
    {
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            seconds = 0;
            return false;
        }

        seconds = parsed > 10_000_000_000L ? parsed / 1000L : parsed;
        return seconds > 0;
    }

    private static (string Type, string Action, string? DataId) ParseBody(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return (string.Empty, string.Empty, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (string.Empty, string.Empty, null);
            }

            var root = doc.RootElement;
            var type = ReadString(root, "type") ?? ReadString(root, "topic") ?? string.Empty;
            var action = ReadString(root, "action") ?? string.Empty;
            string? dataId = null;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                dataId = ReadStringOrNumber(data, "id");
            }

            return (type, action, dataId);
        }
        catch (JsonException)
        {
            return (string.Empty, string.Empty, null);
        }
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

    private static string? ReadStringOrNumber(JsonElement element, string name) =>
        !element.TryGetProperty(name, out var value) ? null
        : value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim()
        : value.ValueKind == JsonValueKind.Number ? value.GetRawText()
        : null;

    private static long? ReadAmountCents(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var amount))
        {
            return null;
        }

        return (long)decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);
    }

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
}
