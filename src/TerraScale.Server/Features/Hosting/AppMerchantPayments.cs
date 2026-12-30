using System.Text.Json;
using System.Text.Json.Serialization;
using Stripe;
using Stripe.Checkout;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing.Providers;

namespace TerraScale.Server.Features.Hosting;

internal static class AppMerchantPayments
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Binding(
        string ProjectId,
        string App,
        string Merchant,
        string? Provider = null,
        string? Label = null,
        string? KeyFile = null,
        string? WebhookFile = null,
        string? Handle = null,
        string? HandleFile = null,
        string? ProductId = null,
        bool Sandbox = false,
        string? ApiBase = null);

    internal static readonly HostingError ProviderError = new(502, "checkout_unavailable", "The payment provider is unavailable.");
    internal static readonly HostingError InvalidEvent = new(400, "invalid_payment_event", "Invalid payment event.");

    internal static AppMerchantDirectory Configure(
        AppOrigins origins,
        bool local,
        bool isLocalDev,
        AppRoutes? routes,
        IHttpClientFactory httpFactory,
        TimeProvider timeProvider)
    {
        var path = Environment.GetEnvironmentVariable("TS_APP_PAYMENTS_FILE");
        var simulate = string.Equals(Environment.GetEnvironmentVariable("TS_APP_TEST_PAYMENTS"), "true", StringComparison.OrdinalIgnoreCase);
        if (simulate)
        {
            if (!local || !string.IsNullOrEmpty(path))
            {
                throw new InvalidOperationException("TS_APP_TEST_PAYMENTS requires isolated local hosting without merchant bindings.");
            }
            return AppMerchantDirectory.Local;
        }
        if (string.IsNullOrEmpty(path))
        {
            return AppMerchantDirectory.Disabled;
        }
        if (!Path.IsPathFullyQualified(path) || (local && !isLocalDev))
        {
            throw new InvalidOperationException("Use TS_APP_PAYMENTS_FILE with an absolute path and HTTPS app origins.");
        }

        var bindings = JsonSerializer.Deserialize<Binding[]>(System.IO.File.ReadAllBytes(path), HostingJson.Options)
            ?? throw new InvalidOperationException("Use an array of merchant bindings in TS_APP_PAYMENTS_FILE.");
        var merchants = new Dictionary<AppKey, List<AppMerchant>>();
        var allowLoopback = local && isLocalDev;
        foreach (var binding in bindings)
        {
            if (binding is null
                || !AppOrigins.IsValidProjectId(binding.ProjectId)
                || !string.Equals(binding.ProjectId, binding.ProjectId.ToUpperInvariant(), StringComparison.Ordinal)
                || !AppOrigins.IsValidName(binding.App)
                || !AppUrlRules.IsField(binding.Merchant))
            {
                throw new InvalidOperationException("Invalid app or merchant identifier in TS_APP_PAYMENTS_FILE.");
            }
            var key = new AppKey(binding.ProjectId, binding.App);
            if (!Uri.TryCreate(origins.Url(key), UriKind.Absolute, out var appUri) || origins.Resolve(appUri.Host) != key)
            {
                throw new InvalidOperationException("Invalid app or merchant identifier in TS_APP_PAYMENTS_FILE.");
            }

            var provider = PaymentProviderIds.Normalize(binding.Provider)
                ?? throw new InvalidOperationException($"Unsupported payment provider '{binding.Provider}' in TS_APP_PAYMENTS_FILE.");
            var merchant = provider switch
            {
                PaymentProviderIds.Stripe => BuildStripe(origins, routes, key, binding, allowLoopback),
                PaymentProviderIds.InfinitePay => BuildInfinitePay(origins, routes, key, binding, httpFactory, allowLoopback),
                PaymentProviderIds.MercadoPago => BuildMercadoPago(origins, routes, key, binding, httpFactory, timeProvider, allowLoopback),
                PaymentProviderIds.Polar => BuildPolar(origins, routes, key, binding, httpFactory, timeProvider, allowLoopback),
                _ => throw new InvalidOperationException($"Unsupported payment provider '{provider}'."),
            };

            if (!merchants.TryGetValue(key, out var list))
            {
                list = [];
                merchants.Add(key, list);
            }

            if (list.Any(existing => string.Equals(existing.Id, merchant.Id, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"Duplicate merchant '{merchant.Id}' for app '{binding.App}' in TS_APP_PAYMENTS_FILE.");
            }

            list.Add(merchant);
        }

        var frozen = merchants.ToDictionary(static pair => pair.Key, static pair => (IReadOnlyList<AppMerchant>)pair.Value.ToArray());
        return new AppMerchantDirectory(key => frozen.TryGetValue(key, out var list) ? list : []);
    }

    private static AppMerchant BuildStripe(
        AppOrigins origins,
        AppRoutes? routes,
        AppKey key,
        Binding binding,
        bool allowLoopback)
    {
        var secret = ReadRequiredSecret(binding.KeyFile, "KeyFile");
        var signingSecret = ReadRequiredSecret(binding.WebhookFile, "WebhookFile");
        var live = secret.StartsWith("sk_live_", StringComparison.Ordinal) || secret.StartsWith("rk_live_", StringComparison.Ordinal);
        if ((!live && !secret.StartsWith("sk_test_", StringComparison.Ordinal) && !secret.StartsWith("rk_test_", StringComparison.Ordinal))
            || secret.Length < 16 || secret.Any(char.IsWhiteSpace)
            || !signingSecret.StartsWith("whsec_", StringComparison.Ordinal) || signingSecret.Length < 16 || signingSecret.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException("Invalid Stripe merchant credentials for hosted app payments.");
        }

        var apiBase = ValidateApiBase(binding.ApiBase, "https://api.stripe.com", allowLoopback);
        var service = new SessionService(new StripeClient(apiKey: secret, apiBase: apiBase));
        var mode = live ? "stripe" : "stripe_test";
        var label = NormalizeLabel(binding.Label, "Stripe");
        return new AppMerchant(
            binding.Merchant,
            PaymentProviderIds.Stripe,
            mode,
            label,
            !live,
            PaymentProviderIds.AllAppCurrencies,
            PaymentProviderIds.StripeCheckoutHosts,
            (order, ct) => ReturnOrigin(origins, routes, key, order.Origin) is { } origin
                ? AppHostedProviderAdapters.CreateStripeAsync(service, origin, key, order, ct)
                : ValueTask.FromResult<CheckoutCreated>(ProviderError),
            (request, _, _) => ValueTask.FromResult(
                AppHostedProviderAdapters.VerifyStripe(key, binding.Merchant, mode, request, signingSecret)),
            allowLoopback);
    }

    private static AppMerchant BuildInfinitePay(
        AppOrigins origins,
        AppRoutes? routes,
        AppKey key,
        Binding binding,
        IHttpClientFactory httpFactory,
        bool allowLoopback)
    {
        var handle = !string.IsNullOrWhiteSpace(binding.Handle)
            ? binding.Handle.Trim().TrimStart('$')
            : ReadRequiredSecret(binding.HandleFile, "Handle or HandleFile").TrimStart('$');
        if (handle.Length is 0 or > 64)
        {
            throw new InvalidOperationException("Invalid InfinitePay handle in TS_APP_PAYMENTS_FILE.");
        }

        var apiKey = ReadOptionalSecret(binding.KeyFile);
        var apiBase = ValidateApiBase(
            binding.ApiBase,
            InfinitePayClient.DefaultApiBase,
            allowLoopback,
            InfinitePayClient.CheckoutApiBase);
        var label = NormalizeLabel(binding.Label, "InfinitePay");
        var isTest = allowLoopback && Uri.TryCreate(apiBase, UriKind.Absolute, out var baseUri) && baseUri.IsLoopback;
        var mode = isTest ? "infinitepay_test" : "infinitepay";
        return new AppMerchant(
            binding.Merchant,
            PaymentProviderIds.InfinitePay,
            mode,
            label,
            isTest,
            PaymentProviderIds.BrlOnly,
            PaymentProviderIds.InfinitePayCheckoutHosts,
            (order, ct) => ReturnOrigin(origins, routes, key, order.Origin) is { } origin
                ? AppHostedProviderAdapters.CreateInfinitePayAsync(
                    httpFactory, apiBase, handle, apiKey, origin, origins.Url(key), key, binding.Merchant, order, allowLoopback, ct)
                : ValueTask.FromResult<CheckoutCreated>(ProviderError),
            (request, lookup, ct) => AppHostedProviderAdapters.VerifyInfinitePayAsync(
                httpFactory, apiBase, handle, apiKey, binding.Merchant, mode, request, lookup, ct),
            allowLoopback);
    }

    private static AppMerchant BuildMercadoPago(
        AppOrigins origins,
        AppRoutes? routes,
        AppKey key,
        Binding binding,
        IHttpClientFactory httpFactory,
        TimeProvider timeProvider,
        bool allowLoopback)
    {
        var accessToken = ReadRequiredSecret(binding.KeyFile, "KeyFile");
        var webhookSecret = ReadRequiredSecret(binding.WebhookFile, "WebhookFile");
        var sandbox = binding.Sandbox || accessToken.StartsWith("TEST-", StringComparison.Ordinal);
        var apiBase = ValidateApiBase(binding.ApiBase, MercadoPagoClient.DefaultApiBase, allowLoopback);
        var mode = sandbox ? "mercadopago_test" : "mercadopago";
        var label = NormalizeLabel(binding.Label, "Mercado Pago");
        return new AppMerchant(
            binding.Merchant,
            PaymentProviderIds.MercadoPago,
            mode,
            label,
            sandbox,
            PaymentProviderIds.AllAppCurrencies,
            PaymentProviderIds.MercadoPagoCheckoutHosts,
            (order, ct) => ReturnOrigin(origins, routes, key, order.Origin) is { } origin
                ? AppHostedProviderAdapters.CreateMercadoPagoAsync(
                    httpFactory, apiBase, accessToken, sandbox, origin, origins.Url(key), key, binding.Merchant, order, allowLoopback, ct)
                : ValueTask.FromResult<CheckoutCreated>(ProviderError),
            (request, lookup, ct) => AppHostedProviderAdapters.VerifyMercadoPagoAsync(
                httpFactory, apiBase, accessToken, webhookSecret, timeProvider, binding.Merchant, mode, request, lookup, ct),
            allowLoopback);
    }

    private static AppMerchant BuildPolar(
        AppOrigins origins,
        AppRoutes? routes,
        AppKey key,
        Binding binding,
        IHttpClientFactory httpFactory,
        TimeProvider timeProvider,
        bool allowLoopback)
    {
        var accessToken = ReadRequiredSecret(binding.KeyFile, "KeyFile");
        var webhookSecret = ReadRequiredSecret(binding.WebhookFile, "WebhookFile");
        var productId = binding.ProductId?.Trim();
        if (productId is not { Length: > 0 and <= 128 })
        {
            throw new InvalidOperationException("Polar hosted app binding requires ProductId in TS_APP_PAYMENTS_FILE.");
        }

        var defaultBase = binding.Sandbox ? PolarClient.SandboxApiBase : PolarClient.DefaultApiBase;
        var apiBase = ValidateApiBase(binding.ApiBase, defaultBase, allowLoopback, PolarClient.DefaultApiBase, PolarClient.SandboxApiBase);
        var mode = binding.Sandbox ? "polar_test" : "polar";
        var label = NormalizeLabel(binding.Label, "Polar");
        return new AppMerchant(
            binding.Merchant,
            PaymentProviderIds.Polar,
            mode,
            label,
            binding.Sandbox,
            PaymentProviderIds.AllAppCurrencies,
            PaymentProviderIds.PolarCheckoutHosts,
            (order, ct) => ReturnOrigin(origins, routes, key, order.Origin) is { } origin
                ? AppHostedProviderAdapters.CreatePolarAsync(
                    httpFactory, apiBase, accessToken, productId, origin, key, order, allowLoopback, ct)
                : ValueTask.FromResult<CheckoutCreated>(ProviderError),
            (request, _, _) => ValueTask.FromResult(
                AppHostedProviderAdapters.VerifyPolar(key, binding.Merchant, mode, request, webhookSecret, timeProvider)),
            allowLoopback);
    }

    private static string ReadRequiredSecret(string? filePath, string field)
    {
        if (filePath is not { Length: > 0 } || !Path.IsPathFullyQualified(filePath))
        {
            throw new InvalidOperationException($"Invalid {field} credential path in TS_APP_PAYMENTS_FILE.");
        }

        var value = System.IO.File.ReadAllText(filePath).Trim();
        if (value.Length == 0)
        {
            throw new InvalidOperationException($"Empty {field} credential file in TS_APP_PAYMENTS_FILE.");
        }

        return value;
    }

    private static string? ReadOptionalSecret(string? filePath)
    {
        if (filePath is not { Length: > 0 })
        {
            return null;
        }

        if (!Path.IsPathFullyQualified(filePath))
        {
            throw new InvalidOperationException("Credential file path in TS_APP_PAYMENTS_FILE must be absolute.");
        }

        var value = System.IO.File.ReadAllText(filePath).Trim();
        return value.Length > 0 ? value : null;
    }

    private static string NormalizeLabel(string? label, string fallback) =>
        label?.Trim() is { Length: > 0 and <= 48 } trimmed ? trimmed : fallback;

    private static string ValidateApiBase(string? configured, string defaultBase, bool allowLoopback, params string[] extraAllowed)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return defaultBase;
        }

        var trimmed = configured.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new InvalidOperationException($"Invalid ApiBase '{configured}' in TS_APP_PAYMENTS_FILE.");
        }

        if (allowLoopback && uri.Scheme is "http" or "https" && uri.IsLoopback)
        {
            return trimmed;
        }

        if (uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && (string.Equals(trimmed, defaultBase, StringComparison.OrdinalIgnoreCase)
                || extraAllowed.Any(allowed => string.Equals(trimmed, allowed, StringComparison.OrdinalIgnoreCase))))
        {
            return trimmed;
        }

        throw new InvalidOperationException($"ApiBase '{configured}' is not permitted in TS_APP_PAYMENTS_FILE.");
    }

    internal static string? ReturnOrigin(AppOrigins origins, AppRoutes? routes, AppKey key, CheckoutReturn? target)
    {
        if (target is null || (origins.Resolve(target.Host) == key && target.PathBase.Length == 0))
        {
            return origins.Url(key);
        }
        return routes?.Resolve(target.Host, target.PathBase, out _) is { } match
            && match.Key == key && match.Prefix == target.PathBase
            ? "https://" + target.Host + match.Prefix
            : null;
    }
}
