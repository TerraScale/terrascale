using System.Globalization;
using TerraScale.Server.Features.Billing.Providers;

namespace TerraScale.Server;

public sealed record InfinitePayConfig(
    string Handle,
    string ApiKey,
    long HobbyPriceBrlCents,
    long ProPriceBrlCents,
    string ApiBase)
{
    public bool IsConfigured => Handle.Length > 0;

    public long? PriceForPlanBrlCents(string slug) =>
        slug switch
        {
            "hobby" when HobbyPriceBrlCents > 0 => HobbyPriceBrlCents,
            "pro" when ProPriceBrlCents > 0 => ProPriceBrlCents,
            _ => null,
        };

    public IReadOnlyList<string> PlanSlugs =>
        !IsConfigured ? []
        : [.. new[] { HobbyPriceBrlCents > 0 ? "hobby" : null, ProPriceBrlCents > 0 ? "pro" : null }.OfType<string>()];
}

public sealed record MercadoPagoConfig(
    string AccessToken,
    string WebhookSecret,
    bool Sandbox,
    long HobbyPriceBrlCents,
    long ProPriceBrlCents,
    string ApiBase)
{
    public bool IsConfigured => AccessToken.Length > 0 && WebhookSecret.Length > 0;

    public bool IsPartial => !IsConfigured && (AccessToken.Length > 0 || WebhookSecret.Length > 0);

    public long? PriceForPlanBrlCents(string slug) =>
        slug switch
        {
            "hobby" when HobbyPriceBrlCents > 0 => HobbyPriceBrlCents,
            "pro" when ProPriceBrlCents > 0 => ProPriceBrlCents,
            _ => null,
        };

    public IReadOnlyList<string> PlanSlugs =>
        !IsConfigured ? []
        : [.. new[] { HobbyPriceBrlCents > 0 ? "hobby" : null, ProPriceBrlCents > 0 ? "pro" : null }.OfType<string>()];
}

public sealed record PolarConfig(
    string AccessToken,
    string WebhookSecret,
    string HobbyProductId,
    string ProProductId,
    string EnterpriseProductId,
    bool Sandbox,
    string ApiBase)
{
    public bool WebhookConfigured => WebhookSecret.Length > 0;

    public bool IsConfigured =>
        AccessToken.Length > 0 && WebhookSecret.Length > 0 && (HobbyProductId.Length > 0 || ProProductId.Length > 0);

    public bool IsPartial =>
        !IsConfigured && (AccessToken.Length > 0 || WebhookSecret.Length > 0 || HobbyProductId.Length > 0 || ProProductId.Length > 0 || EnterpriseProductId.Length > 0);

    public string? ProductForPlan(string slug) =>
        slug switch
        {
            "hobby" when HobbyProductId.Length > 0 => HobbyProductId,
            "pro" when ProProductId.Length > 0 => ProProductId,
            "enterprise" when EnterpriseProductId.Length > 0 => EnterpriseProductId,
            _ => null,
        };

    public string? PlanForProduct(string? productId) =>
        productId is not { Length: > 0 } ? null
        : string.Equals(productId, HobbyProductId, StringComparison.Ordinal) ? "hobby"
        : string.Equals(productId, ProProductId, StringComparison.Ordinal) ? "pro"
        : string.Equals(productId, EnterpriseProductId, StringComparison.Ordinal) ? "enterprise"
        : null;

    public IReadOnlyList<string> PlanSlugs =>
        !IsConfigured ? []
        : [.. new[] { HobbyProductId.Length > 0 ? "hobby" : null, ProProductId.Length > 0 ? "pro" : null }.OfType<string>()];
}

public sealed record PaymentProvidersConfig(
    InfinitePayConfig InfinitePay,
    MercadoPagoConfig MercadoPago,
    PolarConfig Polar)
{
    public const long DefaultHobbyBrlCents = 1800;
    public const long DefaultProBrlCents = 17400;

    public static PaymentProvidersConfig Empty { get; } = new(
        new InfinitePayConfig(string.Empty, string.Empty, DefaultHobbyBrlCents, DefaultProBrlCents, InfinitePayClient.DefaultApiBase),
        new MercadoPagoConfig(string.Empty, string.Empty, false, DefaultHobbyBrlCents, DefaultProBrlCents, MercadoPagoClient.DefaultApiBase),
        new PolarConfig(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, false, PolarClient.DefaultApiBase));

    public bool AnyConfigured(StripeConfig stripe) =>
        stripe.IsConfigured || Polar.IsConfigured || InfinitePay.IsConfigured || MercadoPago.IsConfigured;

    public static PaymentProvidersConfig FromEnvironment(Func<string[], string[], bool, string> readSecret)
    {
        var sharedHobbyBrl = ReadPositiveCents("TS_BILLING_PRICE_HOBBY_BRL", DefaultHobbyBrlCents);
        var sharedProBrl = ReadPositiveCents("TS_BILLING_PRICE_PRO_BRL", DefaultProBrlCents);

        var ipHandle = readSecret(["TS_INFINITEPAY_HANDLE"], ["TS_INFINITEPAY_HANDLE_FILE"], true).TrimStart('$');
        var ipApiKey = readSecret(["TS_INFINITEPAY_API_KEY"], ["TS_INFINITEPAY_API_KEY_FILE"], true);
        var ipHobbyBrl = ReadPositiveCents("TS_INFINITEPAY_PRICE_HOBBY_BRL", sharedHobbyBrl);
        var ipProBrl = ReadPositiveCents("TS_INFINITEPAY_PRICE_PRO_BRL", sharedProBrl);
        var ipApiBase = ReadApiBase("TS_INFINITEPAY_API_BASE", InfinitePayClient.DefaultApiBase);

        var mpToken = readSecret(["TS_MERCADOPAGO_ACCESS_TOKEN"], ["TS_MERCADOPAGO_ACCESS_TOKEN_FILE"], true);
        var mpWebhook = readSecret(["TS_MERCADOPAGO_WEBHOOK_SECRET"], ["TS_MERCADOPAGO_WEBHOOK_SECRET_FILE"], true);
        var mpSandbox = ReadBool("TS_MERCADOPAGO_SANDBOX") || mpToken.StartsWith("TEST-", StringComparison.Ordinal);
        var mpHobbyBrl = ReadPositiveCents("TS_MERCADOPAGO_PRICE_HOBBY_BRL", sharedHobbyBrl);
        var mpProBrl = ReadPositiveCents("TS_MERCADOPAGO_PRICE_PRO_BRL", sharedProBrl);
        var mpApiBase = ReadApiBase("TS_MERCADOPAGO_API_BASE", MercadoPagoClient.DefaultApiBase);

        var polarToken = readSecret(["TS_POLAR_ACCESS_TOKEN"], ["TS_POLAR_ACCESS_TOKEN_FILE"], true);
        var polarWebhook = readSecret(["TS_POLAR_WEBHOOK_SECRET"], ["TS_POLAR_WEBHOOK_SECRET_FILE"], true);
        var polarHobby = readSecret(["TS_POLAR_PRODUCT_HOBBY"], ["TS_POLAR_PRODUCT_HOBBY_FILE"], true);
        var polarPro = readSecret(["TS_POLAR_PRODUCT_PRO"], ["TS_POLAR_PRODUCT_PRO_FILE"], true);
        var polarEnterprise = readSecret(["TS_POLAR_PRODUCT_ENTERPRISE"], ["TS_POLAR_PRODUCT_ENTERPRISE_FILE"], true);
        var polarSandbox = ReadBool("TS_POLAR_SANDBOX");
        var polarDefaultBase = polarSandbox ? PolarClient.SandboxApiBase : PolarClient.DefaultApiBase;
        var polarApiBase = ReadApiBase("TS_POLAR_API_BASE", polarDefaultBase);

        return new PaymentProvidersConfig(
            new InfinitePayConfig(ipHandle, ipApiKey, ipHobbyBrl, ipProBrl, ipApiBase),
            new MercadoPagoConfig(mpToken, mpWebhook, mpSandbox, mpHobbyBrl, mpProBrl, mpApiBase),
            new PolarConfig(polarToken, polarWebhook, polarHobby, polarPro, polarEnterprise, polarSandbox, polarApiBase));
    }

    public void AppendProductionProblems(List<string> problems)
    {
        if (!string.Equals(InfinitePay.ApiBase, InfinitePayClient.DefaultApiBase, StringComparison.Ordinal)
            && !string.Equals(InfinitePay.ApiBase, InfinitePayClient.CheckoutApiBase, StringComparison.Ordinal))
        {
            problems.Add($"TS_INFINITEPAY_API_BASE must be unset or an official InfinitePay HTTPS endpoint in production.");
        }

        if (!string.Equals(MercadoPago.ApiBase, MercadoPagoClient.DefaultApiBase, StringComparison.Ordinal))
        {
            problems.Add($"TS_MERCADOPAGO_API_BASE must be unset or {MercadoPagoClient.DefaultApiBase} in production.");
        }

        if (!string.Equals(Polar.ApiBase, PolarClient.DefaultApiBase, StringComparison.Ordinal)
            && !string.Equals(Polar.ApiBase, PolarClient.SandboxApiBase, StringComparison.Ordinal))
        {
            problems.Add($"TS_POLAR_API_BASE must be unset or an official Polar HTTPS endpoint in production.");
        }
    }

    public void AppendOptionalWarnings(List<string> warnings)
    {
        if (MercadoPago.IsPartial)
        {
            warnings.Add("Mercado Pago billing is disabled because it is partially configured; set TS_MERCADOPAGO_ACCESS_TOKEN and TS_MERCADOPAGO_WEBHOOK_SECRET.");
        }

        if (Polar.IsPartial)
        {
            warnings.Add("Polar billing is disabled because it is partially configured; set TS_POLAR_ACCESS_TOKEN, TS_POLAR_WEBHOOK_SECRET, and TS_POLAR_PRODUCT_HOBBY or TS_POLAR_PRODUCT_PRO.");
        }
    }

    private static long ReadPositiveCents(string name, long fallback) =>
        Environment.GetEnvironmentVariable(name) is not { Length: > 0 } raw
            ? fallback
            : long.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : throw new InvalidOperationException($"{name} must be a positive integer in minor units, not '{raw}'.");

    private static bool ReadBool(string name) =>
        string.Equals(Environment.GetEnvironmentVariable(name)?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static string ReadApiBase(string name, string fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name)?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        var trimmed = raw.TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.UserInfo.Length == 0
            && uri.Query.Length == 0
            && uri.Fragment.Length == 0
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            return trimmed;
        }

        throw new InvalidOperationException($"{name} '{raw}' must be an https URL or an http loopback URL without credentials, query, or fragment.");
    }
}
