using System.Collections.Frozen;

namespace TerraScale.Server.Features.Billing.Providers;

public static class PaymentProviderIds
{
    public const string Stripe = "stripe";
    public const string Polar = "polar";
    public const string InfinitePay = "infinitepay";
    public const string MercadoPago = "mercadopago";
    public const string Platform = "platform";
    public const string Local = "local";

    public const string PolarPrefix = "polar:";
    public const string InfinitePayPrefix = "ip:";
    public const string MercadoPagoPrefix = "mp:";

    public static readonly FrozenSet<string> StripeCheckoutHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "checkout.stripe.com",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> InfinitePayCheckoutHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "checkout.infinitepay.io",
        "checkout.infinitepay.com.br",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> MercadoPagoCheckoutHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "www.mercadopago.com",
        "www.mercadopago.com.br",
        "www.mercadopago.com.ar",
        "www.mercadopago.com.mx",
        "www.mercadopago.cl",
        "www.mercadopago.com.co",
        "www.mercadopago.com.pe",
        "www.mercadopago.com.uy",
        "sandbox.mercadopago.com",
        "sandbox.mercadopago.com.br",
        "sandbox.mercadopago.com.ar",
        "sandbox.mercadopago.com.mx",
        "sandbox.mercadopago.cl",
        "sandbox.mercadopago.com.co",
        "sandbox.mercadopago.com.pe",
        "sandbox.mercadopago.com.uy",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> PolarCheckoutHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "buy.polar.sh",
        "checkout.polar.sh",
        "polar.sh",
        "sandbox.polar.sh",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> BrlOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "brl",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> AllAppCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "brl",
        "usd",
        "eur",
        "gbp",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static string? Normalize(string? provider) =>
        provider?.Trim().ToLowerInvariant() switch
        {
            null or "" or Stripe => Stripe,
            Polar => Polar,
            InfinitePay or "infinite_pay" or "infinite-pay" => InfinitePay,
            MercadoPago or "mercado_pago" or "mercado-pago" => MercadoPago,
            _ => null,
        };

    public static string DisplayName(string? provider) =>
        provider switch
        {
            Polar => "Polar",
            InfinitePay => "InfinitePay (Pix)",
            MercadoPago => "Mercado Pago",
            Platform => "Platform owner",
            Local => "Local test",
            _ => "Stripe",
        };

    public static string ProviderOfSubscription(string? subscriptionId) =>
        subscriptionId is not { Length: > 0 } ? Stripe
        : subscriptionId.StartsWith(PolarPrefix, StringComparison.Ordinal) ? Polar
        : subscriptionId.StartsWith(InfinitePayPrefix, StringComparison.Ordinal) ? InfinitePay
        : subscriptionId.StartsWith(MercadoPagoPrefix, StringComparison.Ordinal) ? MercadoPago
        : Stripe;

    public static string ProviderOfCustomer(string? customerId) =>
        customerId is not { Length: > 0 } ? Stripe
        : customerId.StartsWith(PolarPrefix, StringComparison.Ordinal) ? Polar
        : customerId.StartsWith(InfinitePayPrefix, StringComparison.Ordinal) ? InfinitePay
        : customerId.StartsWith(MercadoPagoPrefix, StringComparison.Ordinal) ? MercadoPago
        : Stripe;

    public static bool IsStripeSubscription(string? subscriptionId) =>
        subscriptionId is { Length: > 0 } && ProviderOfSubscription(subscriptionId) == Stripe;

    public static bool IsStripeCustomer(string? customerId) =>
        customerId is { Length: > 0 } && ProviderOfCustomer(customerId) == Stripe;

    public static bool IsPrepaidProvider(string? provider) =>
        provider is InfinitePay or MercadoPago;

    public static bool SupportsPortal(string? provider) =>
        provider is Stripe or Polar;

    public static bool SupportsMeteredUsage(string? provider) =>
        provider is null or "" or Stripe;

    public static string StripPrefix(string value, string prefix) =>
        value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : value;

    public static Uri BuildApiUri(string apiBase, string relativePath)
    {
        var normalized = apiBase.TrimEnd('/') + "/";
        return new Uri(new Uri(normalized, UriKind.Absolute), relativePath.TrimStart('/'));
    }

    public static bool IsAllowedRedirectUrl(string? url, IReadOnlySet<string> allowedHosts, bool allowLoopbackHttp)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0)
        {
            return false;
        }

        if (allowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
        {
            return true;
        }

        return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && allowedHosts.Contains(uri.Host);
    }
}
