using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine.Storage;

namespace TerraScale.Hosting;

public sealed record CheckoutRedirect(string Location);
public sealed record CheckoutReturn(string Host, string PathBase);
public sealed record CheckoutOpened(string Session, string Location);
public sealed record PaymentQuote(string Reference, int Amount, string Currency, string Title, string Language);
public sealed record PaymentNotice(AppPayment Payment, string Session);
public readonly record struct PaymentIgnored;
public readonly union CheckoutResult(CheckoutRedirect, HostingError);
public readonly union CheckoutCreated(CheckoutOpened, HostingError);
public readonly union PaymentQuoteResult(PaymentQuote, HostingError);
public readonly union PaymentEvent(PaymentNotice, PaymentIgnored, HostingError);
public sealed record PaymentWebhookRequest(
    string Body,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, string> Query);
public delegate ValueTask<CheckoutOrder?> LookupCheckoutOrder(string reference, CancellationToken ct);
public delegate ValueTask<CheckoutCreated> CreateCheckout(CheckoutOrder order, CancellationToken ct);
public delegate ValueTask<PaymentEvent> ReadPaymentEvent(PaymentWebhookRequest request, LookupCheckoutOrder lookup, CancellationToken ct);
public delegate ValueTask<AppCallResult> InvokeAppPayment(
    AppKey key, AppCaller? user, AppTenant? tenant, AppCall call, CancellationToken cancellationToken);

public sealed record AppMerchant(
    string Id,
    string Provider,
    string Mode,
    string Label,
    bool IsTest,
    IReadOnlySet<string> Currencies,
    IReadOnlySet<string> AllowedHosts,
    CreateCheckout? Open,
    ReadPaymentEvent? Verify,
    bool AllowLoopbackHttp = false)
{
    public static readonly FrozenSet<string> AllCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "brl",
        "usd",
        "eur",
        "gbp",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly FrozenSet<string> NoHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public bool SupportsCurrency(string currency) =>
        Currencies.Count == 0 || Currencies.Contains(currency);

    public bool IsAllowedRedirect(Uri destination) =>
        destination.UserInfo.Length == 0
        && ((AllowLoopbackHttp && destination.Scheme == Uri.UriSchemeHttp && destination.IsLoopback)
            || (destination.Scheme == Uri.UriSchemeHttps && destination.IsDefaultPort && AllowedHosts.Contains(destination.Host)));

    public IEnumerable<string> FormActionOrigins()
    {
        foreach (var host in AllowedHosts)
        {
            yield return "https://" + host;
        }
    }
}

public sealed class AppMerchantDirectory(Func<AppKey, IReadOnlyList<AppMerchant>> resolve)
{
    private static readonly AppMerchant LocalMerchant = new(
        "local",
        "local",
        "local",
        "Local test",
        true,
        AppMerchant.AllCurrencies,
        AppMerchant.NoHosts,
        null,
        null);

    public IReadOnlyList<AppMerchant> For(AppKey key) => resolve(key);

    public AppMerchant? Primary(AppKey key) => resolve(key) is [var first, ..] ? first : null;

    public AppMerchant? Find(AppKey key, string merchantId)
    {
        foreach (var merchant in resolve(key))
        {
            if (string.Equals(merchant.Id, merchantId, StringComparison.Ordinal))
            {
                return merchant;
            }
        }

        return null;
    }

    public static AppMerchantDirectory Disabled { get; } = new(static _ => []);
    public static AppMerchantDirectory Local { get; } = new(static _ => [LocalMerchant]);
}

public readonly record struct PaymentTenantUnavailable;
public readonly record struct PaymentMembershipLost;
public readonly union PaymentTenantResult(AppTenant, PaymentTenantUnavailable, PaymentMembershipLost, HostingError);
public delegate ValueTask<PaymentTenantResult> ResolvePaymentTenant(AppKey authKey, string userId, string tenantId, CancellationToken ct);

public sealed record PaymentConfirmation(AppKey Key, string Reference, AppPayment? Payment = null, string? Merchant = null, string? Session = null);
public delegate ValueTask<HostingResult?> RoutePaymentConfirmation(PaymentConfirmation confirmation, CancellationToken ct);

public sealed class AppPayments(
    AppMerchantDirectory merchants, PaymentStore store, InvokeAppPayment invoke, TimeProvider time, ResolvePaymentTenant? resolveTenant = null, RoutePaymentConfirmation? route = null) : IDisposable
{
    public const string QuoteExport = "payment_quote";
    public const string ConfirmExport = "payment_confirm";
    private const int MaxAmount = 99_999_999;
    private readonly KeyedGatePool gates = new();

    internal async ValueTask<PaymentQuoteResult> QuoteAsync(
        AppKey key, AppCaller user, AppTenant? tenant, string page, string reference, CancellationToken ct)
    {
        if (!AppUrlRules.IsField(reference) || !AppUrlRules.IsPageUrl(page) || user.Id.Length == 0)
        {
            return HostingError.Invalid("Use the checkout link on the application page.");
        }

        var meta = JsonSerializer.SerializeToElement(new
        {
            reference,
            page,
            user,
            tenant,
        }, HostingJson.Options);

        return await invoke(key, user, tenant, new AppCall(QuoteExport, meta), ct) switch
        {
            AppCallOutput output => ParseQuote(output.Meta, reference),
            HostingError error => error,
        };
    }

    private static PaymentQuoteResult ParseQuote(JsonElement meta, string reference)
    {
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Conflict();
        }

        if (meta.TryGetProperty("status", out var status)
            && (status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code) || code != 200))
        {
            return HostingError.Conflict();
        }

        if (!meta.TryGetProperty("reference", out var quotedRef)
            || quotedRef.ValueKind != JsonValueKind.String
            || !quotedRef.ValueEquals(reference))
        {
            return HostingError.Conflict();
        }

        if (!meta.TryGetProperty("amount", out var amountElement)
            || amountElement.ValueKind != JsonValueKind.Number
            || !amountElement.TryGetInt32(out var amount)
            || amount is < 1 or > MaxAmount)
        {
            return HostingError.Conflict();
        }

        if (!meta.TryGetProperty("currency", out var currencyElement)
            || currencyElement.ValueKind != JsonValueKind.String
            || currencyElement.GetString() is not { Length: 3 } rawCurrency
            || !char.IsAsciiLetter(rawCurrency[0])
            || !char.IsAsciiLetter(rawCurrency[1])
            || !char.IsAsciiLetter(rawCurrency[2]))
        {
            return HostingError.Conflict();
        }

        if (!meta.TryGetProperty("title", out var titleElement)
            || titleElement.ValueKind != JsonValueKind.String
            || titleElement.GetString() is not { Length: >= 1 and <= 256 } title
            || string.IsNullOrWhiteSpace(title))
        {
            return HostingError.Conflict();
        }

        var language = "en";
        if (meta.TryGetProperty("language", out var languageElement) && languageElement.ValueKind != JsonValueKind.Null)
        {
            if (languageElement.ValueKind != JsonValueKind.String)
            {
                return HostingError.Conflict();
            }

            language = languageElement.ValueEquals("pt-BR") ? "pt-BR" : "en";
        }

        return new PaymentQuote(reference, amount, rawCurrency.ToLowerInvariant(), title, language);
    }

    internal IReadOnlyList<AppMerchant> Merchants(AppKey key) => merchants.For(key);

    internal IReadOnlyList<AppMerchant> MerchantsForCurrency(AppKey key, string currency) =>
        [.. merchants.For(key).Where(merchant => merchant.SupportsCurrency(currency))];

    internal AppMerchant? Merchant(AppKey key, string? merchantId)
    {
        if (merchantId is { Length: > 0 } id)
        {
            return merchants.Find(key, id);
        }

        var list = merchants.For(key);
        return list.Count == 1 ? list[0]
            : list.FirstOrDefault(static merchant => merchant.Provider == "stripe");
    }

    internal async ValueTask<CheckoutResult> StartAsync(AppKey key, AppKey authKey, AppTenant? tenant, AppMerchant merchant, string userId, string page,
        string reference, string currency, int amount, CheckoutReturn target, CancellationToken ct)
    {
        if (!merchant.SupportsCurrency(currency))
        {
            return HostingError.Invalid("This payment method does not support the order currency.");
        }

        using var lease = await gates.AcquireAsync(key.Id + "/" + reference, ct);
        var now = time.GetUtcNow();
        var payment = new AppPayment(reference, Guid.NewGuid().ToString("N"), amount, currency, merchant.Mode);
        var candidate = new CheckoutOrder(payment, userId, page, merchant.Id, now, Origin: target,
            TenantId: tenant?.Id, AuthApp: tenant is null ? null : authKey.Name);
        PaymentSaved record = await store.ReadAsync(key, reference, ct) switch
        {
            MissingOrder => await store.CreateAsync(key, candidate, ct),
            SavedOrder found when found.Order.Payment with { Receipt = payment.Receipt } == payment
                && found.Order.Merchant == merchant.Id && found.Order.UserId == userId
                && found.Order.TenantId == candidate.TenantId && found.Order.AuthApp == candidate.AuthApp
                && SamePath(found.Order.Page, page)
                && (found.Order.Origin is null || found.Order.Origin == target) =>
                !found.Order.Confirmed && merchant.Provider != "local" && merchant.Open is not null
                    && now - found.Order.Created >= TimeSpan.FromHours(23)
                    ? await store.SaveAsync(key, found, candidate, ct)
                    : !found.Order.Confirmed && found.Order.Page != page
                        ? await store.SaveAsync(key, found, found.Order with { Page = page }, ct)
                        : found,
            SavedOrder found when !found.Order.Confirmed
                && found.Order.Payment.Amount == amount
                && found.Order.Payment.Currency == currency
                && found.Order.UserId == userId
                && found.Order.TenantId == candidate.TenantId && found.Order.AuthApp == candidate.AuthApp
                && SamePath(found.Order.Page, page)
                && (found.Order.Origin is null || found.Order.Origin == target) =>
                merchant.Provider != "local" && merchant.Open is not null
                    && now - found.Order.Created >= TimeSpan.FromHours(23)
                    ? await store.SaveAsync(key, found, candidate, ct)
                    : now - found.Order.Created < TimeSpan.FromHours(23)
                        ? await store.SaveAsync(key, found, found.Order with
                        {
                            Payment = payment,
                            Merchant = merchant.Id,
                            Page = page,
                            Session = "",
                            Origin = target,
                        }, ct)
                        : HostingError.Conflict(),
            SavedOrder => HostingError.Conflict(),
            HostingError error => error,
        };
        return record switch
        {
            SavedOrder found when found.Order.Confirmed || merchant.Provider == "local" =>
                await RouteCheckoutAsync(key, found, ct) switch
                {
                    HostingSuccess => new CheckoutRedirect(page),
                    HostingError error => error,
                },
            SavedOrder found when merchant.Open is not null && now - found.Order.Created < TimeSpan.FromHours(23) =>
                await merchant.Open(found.Order, ct) switch
                {
                    CheckoutOpened opened => await RedirectAsync(key, merchant, found, opened, ct),
                    HostingError error => error,
                },
            SavedOrder => new HostingError(409, "checkout_expired", "Ask the merchant to review this order before paying again."),
            HostingError error => error,
        };
    }

    private static bool SamePath(string left, string right) =>
        PagePath(left).SequenceEqual(PagePath(right));

    private static ReadOnlySpan<char> PagePath(string page)
    {
        var end = page.AsSpan().IndexOfAny('?', '#');
        return end < 0 ? page.AsSpan() : page.AsSpan(0, end);
    }

    private async ValueTask<CheckoutResult> RedirectAsync(
        AppKey key, AppMerchant merchant, SavedOrder record, CheckoutOpened target, CancellationToken ct)
    {
        if (target.Session.Length is 0 or > 255
            || !Uri.TryCreate(target.Location, UriKind.Absolute, out var destination)
            || !merchant.IsAllowedRedirect(destination))
        {
            return HostingError.Failed();
        }
        if (record.Order.Session.Length > 0)
        {
            return record.Order.Session == target.Session ? new CheckoutRedirect(destination.AbsoluteUri) : HostingError.Conflict();
        }
        return await store.SaveAsync(key, record, record.Order with { Session = target.Session }, ct) switch
        {
            SavedOrder => new CheckoutRedirect(destination.AbsoluteUri),
            HostingError error => error,
        };
    }

    internal async ValueTask<HostingResult> ReceiveAsync(
        AppKey key, AppMerchant merchant, PaymentWebhookRequest request, CancellationToken ct)
    {
        if (merchant.Verify is null)
        {
            return HostingError.Missing();
        }

        async ValueTask<CheckoutOrder?> LookupAsync(string reference, CancellationToken token) =>
            AppUrlRules.IsField(reference) && await store.ReadAsync(key, reference, token) is SavedOrder found
                ? found.Order
                : null;

        return await merchant.Verify(request, LookupAsync, ct) switch
        {
            PaymentIgnored => new HostingSuccess(),
            PaymentNotice notice => await MatchAsync(key, merchant, notice, ct),
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> MatchAsync(AppKey key, AppMerchant merchant, PaymentNotice notice, CancellationToken ct)
    {
        return await RequestConfirmationAsync(new PaymentConfirmation(key, notice.Payment.Reference,
            notice.Payment, merchant.Id, notice.Session), ct).ConfigureAwait(false);
    }

    private async ValueTask<HostingResult> RouteCheckoutAsync(AppKey key, SavedOrder stored, CancellationToken ct)
    {
        var order = stored.Order;
        var request = new PaymentConfirmation(key, order.Payment.Reference, order.Payment, order.Merchant, order.Session);
        if (route is not null && await route(request, ct).ConfigureAwait(false) is { } remote) { return remote; }
        return await ConfirmAsync(key, stored, ct).ConfigureAwait(false);
    }

    private async ValueTask<HostingResult> RequestConfirmationAsync(PaymentConfirmation request, CancellationToken ct)
    {
        if (route is not null && await route(request, ct).ConfigureAwait(false) is { } remote) { return remote; }
        return await ConfirmOnOwnerAsync(request, ct).ConfigureAwait(false);
    }

    public async ValueTask<HostingResult> ConfirmOnOwnerAsync(PaymentConfirmation request, CancellationToken ct)
    {
        var key = request.Key;
        using var lease = await gates.AcquireAsync(key.Id + "/" + request.Reference, ct);
        return await store.ReadAsync(key, request.Reference, ct) switch
        {
            SavedOrder found when request.Payment is null && found.Order.Confirmed => await ConfirmAsync(key, found, ct),
            SavedOrder found when found.Order.Payment == request.Payment && found.Order.Merchant == request.Merchant
                && found.Order.Session == request.Session && (found.Order.Session.Length != 0 || found.Order.Confirmed
                    || merchants.Find(key, found.Order.Merchant)?.Provider == "local") => await ConfirmAsync(key, found, ct),
            SavedOrder or MissingOrder when request.Payment is null => HostingError.Missing(),
            SavedOrder or MissingOrder => HostingError.Conflict(),
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> ConfirmAsync(AppKey key, SavedOrder stored, CancellationToken ct)
    {
        if (stored.Order.Applied) { return new HostingSuccess(); }
        var now = time.GetUtcNow();
        if (stored.Order.ClaimUntil > now)
        {
            return new HostingError(503, "payment_claimed", "Confirmation is in progress. Retry this receipt shortly.");
        }

        var claim = stored.Order with { Confirmed = true, ClaimUntil = now.AddMinutes(2) };
        if (await store.SaveAsync(key, stored, claim, ct).ConfigureAwait(false) is not SavedOrder claimed)
        {
            return HostingError.Storage();
        }

        var result = await ApplyAsync(key, claimed, ct).ConfigureAwait(false);
        if (result is HostingError)
        {
            _ = await store.SaveAsync(key, claimed, claim with { ClaimUntil = null }, CancellationToken.None).ConfigureAwait(false);
        }
        return result;
    }

    public async ValueTask<HostingResult> RetryAsync(AppKey key, string reference, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppUrlRules.IsField(reference))
        {
            return HostingError.Invalid("Supply the order reference.");
        }

        return await RequestConfirmationAsync(new PaymentConfirmation(key, reference), ct).ConfigureAwait(false);
    }

    private async ValueTask<HostingResult> ApplyAsync(AppKey key, SavedOrder record, CancellationToken ct)
    {
        var order = record.Order;
        AppTenant? tenant = null;
        if (order.TenantId is { } tenantId)
        {
            PaymentTenantResult resolution = resolveTenant is not null && order.AuthApp is { } authApp
                ? await resolveTenant(new AppKey(key.ProjectId, authApp), order.UserId, tenantId, ct)
                : new PaymentTenantUnavailable();
            var reason = resolution switch
            {
                AppTenant resolved when resolved.Id == tenantId => null,
                AppTenant or PaymentTenantUnavailable => "The original tenant is unavailable.",
                PaymentMembershipLost => "The buyer is no longer a member of the original tenant.",
                HostingError => "Tenant access could not be verified.",
            };
            if (reason is not null)
            {
                if (order.AttentionReason != reason
                    && await store.SaveAsync(key, record, order with { AttentionReason = reason, ClaimUntil = null }, ct) is HostingError failure)
                {
                    return failure;
                }

                return new HostingError(409, "payment_pending", "Payment received. The merchant must review this order.");
            }

            tenant = resolution is AppTenant current ? current : null;
        }

        var payment = order.Payment;
        var meta = JsonSerializer.SerializeToElement(new
        {
            reference = payment.Reference,
            receipt = payment.Receipt,
            amount = payment.Amount,
            currency = payment.Currency,
            mode = payment.Mode,
            userId = order.UserId,
            tenant,
            page = order.Page,
            invocationId = PaymentInvocationId(payment),
        }, HostingJson.Options);
        var user = new AppCaller(order.UserId, null);
        return await invoke(key, user, tenant, new AppCall(ConfirmExport, meta), ct) switch
        {
            AppCallOutput output when IsAcceptedConfirmation(output.Meta, payment) =>
                await store.SaveAsync(key, record, order with { Applied = true, AttentionReason = null, ClaimUntil = null }, ct) switch
                {
                    SavedOrder => new HostingSuccess(),
                    HostingError error => error,
                },
            AppCallOutput => new HostingError(409, "payment_pending", "Payment received. The application must confirm this receipt."),
            HostingError error => error,
        };
    }

    private static bool IsAcceptedConfirmation(JsonElement meta, AppPayment payment)
    {
        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("status", out var status)
            || status.ValueKind != JsonValueKind.Number
            || !status.TryGetInt32(out var code)
            || code != 200)
        {
            return false;
        }

        if (meta.TryGetProperty("reference", out var reference)
            && (reference.ValueKind != JsonValueKind.String || !reference.ValueEquals(payment.Reference)))
        {
            return false;
        }

        if (meta.TryGetProperty("receipt", out var receipt)
            && (receipt.ValueKind != JsonValueKind.String || !receipt.ValueEquals(payment.Receipt)))
        {
            return false;
        }

        if (meta.TryGetProperty("amount", out var amount)
            && (amount.ValueKind != JsonValueKind.Number || !amount.TryGetInt32(out var confirmedAmount) || confirmedAmount != payment.Amount))
        {
            return false;
        }

        if (meta.TryGetProperty("currency", out var currency)
            && (currency.ValueKind != JsonValueKind.String
                || !string.Equals(currency.GetString(), payment.Currency, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private static string PaymentInvocationId(AppPayment payment)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"payment:{payment.Receipt}"), hash);
        return Convert.ToHexStringLower(hash[..16]);
    }

    public void Dispose() => gates.Dispose();
}
