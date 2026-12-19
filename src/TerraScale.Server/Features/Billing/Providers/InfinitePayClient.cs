using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Features.Billing.Providers;

public readonly record struct ProviderTransportError(string Message);

public readonly record struct ProviderWebhookIgnored;

public readonly record struct ProviderWebhookInvalid(string Message);

public sealed record InfinitePayLinkOpened(string Slug, string Url);

public readonly union InfinitePayLinkOutcome(InfinitePayLinkOpened, ProviderTransportError);

public sealed record InfinitePayPaymentStatus(
    bool Paid,
    long Amount,
    long PaidAmount,
    string CaptureMethod,
    string TransactionNsu,
    string OrderNsu,
    string? ReceiptUrl);

public readonly union InfinitePayCheckOutcome(InfinitePayPaymentStatus, ProviderTransportError);

public sealed record InfinitePayWebhookPayload(
    string OrderNsu,
    string TransactionNsu,
    string InvoiceSlug,
    long Amount,
    long PaidAmount,
    string CaptureMethod,
    string? ReceiptUrl);

public readonly union InfinitePayWebhookParseOutcome(InfinitePayWebhookPayload, ProviderWebhookInvalid);

public static class InfinitePayClient
{
    public const string DefaultApiBase = "https://api.infinitepay.io";
    public const string CheckoutApiBase = "https://api.checkout.infinitepay.io";

    public static async ValueTask<InfinitePayLinkOutcome> CreateLinkAsync(
        HttpClient http,
        string apiBase,
        string handle,
        string? apiKey,
        string orderNsu,
        string description,
        long amountCents,
        string redirectUrl,
        string webhookUrl,
        bool allowLoopbackHttp,
        CancellationToken cancellationToken)
    {
        var endpoint = LinkEndpoint(apiBase);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (apiKey is { Length: > 0 } key)
        {
            request.Headers.TryAddWithoutValidation("X-Api-Key", key);
        }

        var body = JsonSerializer.Serialize(new
        {
            handle,
            order_nsu = orderNsu,
            redirect_url = redirectUrl,
            webhook_url = webhookUrl,
            items = new[]
            {
                new
                {
                    quantity = 1,
                    price = amountCents,
                    description,
                },
            },
        });
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProviderTransportError($"InfinitePay returned HTTP {(int)response.StatusCode}.");
            }

            using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProviderTransportError("InfinitePay returned an empty checkout response.");
            }

            var root = doc.RootElement;
            var url = ReadString(root, "url") ?? ReadString(root, "checkout_url");
            if (url is not { Length: > 0 } || !PaymentProviderIds.IsAllowedRedirectUrl(url, PaymentProviderIds.InfinitePayCheckoutHosts, allowLoopbackHttp))
            {
                return new ProviderTransportError("InfinitePay returned an invalid checkout URL.");
            }

            var slug = ReadString(root, "invoice_slug") ?? ReadString(root, "slug") ?? ExtractSlug(url) ?? orderNsu;
            return new InfinitePayLinkOpened(slug, url);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new ProviderTransportError("InfinitePay checkout request failed.");
        }
    }

    public static async ValueTask<InfinitePayCheckOutcome> CheckPaymentAsync(
        HttpClient http,
        string apiBase,
        string handle,
        string? apiKey,
        string orderNsu,
        string transactionNsu,
        string slug,
        CancellationToken cancellationToken)
    {
        var endpoint = CheckEndpoint(apiBase);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (apiKey is { Length: > 0 } key)
        {
            request.Headers.TryAddWithoutValidation("X-Api-Key", key);
        }

        var body = JsonSerializer.Serialize(new
        {
            handle,
            order_nsu = orderNsu,
            transaction_nsu = transactionNsu,
            slug,
        });
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ProviderTransportError($"InfinitePay payment check returned HTTP {(int)response.StatusCode}.");
            }

            using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProviderTransportError("InfinitePay payment check returned an empty response.");
            }

            var root = doc.RootElement;
            var success = !root.TryGetProperty("success", out var successEl) || successEl.ValueKind != JsonValueKind.False;
            var paid = success && root.TryGetProperty("paid", out var paidEl) && paidEl.ValueKind == JsonValueKind.True;
            var amount = ReadInt64(root, "amount") ?? 0;
            var paidAmount = ReadInt64(root, "paid_amount") ?? amount;
            var captureMethod = ReadString(root, "capture_method") ?? string.Empty;
            var returnedOrder = ReadString(root, "order_nsu") ?? orderNsu;
            var returnedTx = ReadString(root, "transaction_nsu") ?? transactionNsu;
            var receiptUrl = ReadString(root, "receipt_url");
            return new InfinitePayPaymentStatus(paid, amount, paidAmount, captureMethod, returnedTx, returnedOrder, receiptUrl);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new ProviderTransportError("InfinitePay payment check failed.");
        }
    }

    public static InfinitePayWebhookParseOutcome ParseWebhook(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return new ProviderWebhookInvalid("InfinitePay webhook body is empty.");
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProviderWebhookInvalid("InfinitePay webhook body must be a JSON object.");
            }

            var root = doc.RootElement;
            var orderNsu = ReadString(root, "order_nsu");
            var transactionNsu = ReadString(root, "transaction_nsu");
            var invoiceSlug = ReadString(root, "invoice_slug") ?? ReadString(root, "slug");
            if (orderNsu is not { Length: > 0 and <= 128 }
                || transactionNsu is not { Length: > 0 and <= 128 }
                || invoiceSlug is not { Length: > 0 and <= 128 })
            {
                return new ProviderWebhookInvalid("InfinitePay webhook is missing order_nsu, transaction_nsu, or invoice_slug.");
            }

            var amount = ReadInt64(root, "amount") ?? 0;
            var paidAmount = ReadInt64(root, "paid_amount") ?? amount;
            var captureMethod = ReadString(root, "capture_method") ?? string.Empty;
            var receiptUrl = ReadString(root, "receipt_url");
            return new InfinitePayWebhookPayload(orderNsu, transactionNsu, invoiceSlug, amount, paidAmount, captureMethod, receiptUrl);
        }
        catch (JsonException)
        {
            return new ProviderWebhookInvalid("InfinitePay webhook body is not valid JSON.");
        }
    }

    private static Uri LinkEndpoint(string apiBase) =>
        Uri.TryCreate(apiBase, UriKind.Absolute, out var uri) && uri.Host.Equals("api.checkout.infinitepay.io", StringComparison.OrdinalIgnoreCase)
            ? PaymentProviderIds.BuildApiUri(apiBase, "links")
            : PaymentProviderIds.BuildApiUri(apiBase, "invoices/public/checkout/links");

    private static Uri CheckEndpoint(string apiBase) =>
        Uri.TryCreate(apiBase, UriKind.Absolute, out var uri) && uri.Host.Equals("api.checkout.infinitepay.io", StringComparison.OrdinalIgnoreCase)
            ? PaymentProviderIds.BuildApiUri(apiBase, "payment_check")
            : PaymentProviderIds.BuildApiUri(apiBase, "invoices/public/checkout/payment_check");

    private static string? ExtractSlug(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var segment = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return segment is { Length: > 0 and <= 128 } ? segment : null;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;

    private static long? ReadInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed)
            ? parsed
            : null;
}
