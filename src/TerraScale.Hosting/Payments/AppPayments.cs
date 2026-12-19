using System.Collections.Frozen;
using Microsoft.AspNetCore.Http;
using TerraScale.Engine.Storage;

namespace TerraScale.Hosting;

public sealed record CheckoutRedirect(string Location);
public sealed record CheckoutReturn(string Host, string PathBase);
public sealed record CheckoutOpened(string Session, string Location);
public sealed record PaymentNotice(AppPayment Payment, string Session);
public readonly record struct PaymentIgnored;
public readonly union CheckoutResult(CheckoutRedirect, HostingError);
public readonly union CheckoutCreated(CheckoutOpened, HostingError);
public readonly union PaymentEvent(PaymentNotice, PaymentIgnored, HostingError);
public sealed record PaymentWebhookRequest(
    string Body,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, string> Query);
public delegate ValueTask<CheckoutOrder?> LookupCheckoutOrder(string reference, CancellationToken ct);
public delegate ValueTask<CheckoutCreated> CreateCheckout(CheckoutOrder order, CancellationToken ct);
public delegate ValueTask<PaymentEvent> ReadPaymentEvent(PaymentWebhookRequest request, LookupCheckoutOrder lookup, CancellationToken ct);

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

public sealed class AppPayments(
    AppMerchantDirectory merchants, PaymentStore store, AppService apps, TimeProvider time) : IDisposable
{
    private readonly KeyedGatePool gates = new();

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

    internal async ValueTask<CheckoutResult> StartAsync(AppKey key, AppMerchant merchant, string userId, string page,
        string reference, string currency, int amount, CheckoutReturn target, CancellationToken ct)
    {
        if (!merchant.SupportsCurrency(currency))
        {
            return HostingError.Invalid("This payment method does not support the order currency.");
        }

        using var lease = await gates.AcquireAsync(key.Id + "/" + reference, ct);
        var now = time.GetUtcNow();
        var payment = new AppPayment(reference, Guid.NewGuid().ToString("N"), amount, currency, merchant.Mode);
        var candidate = new CheckoutOrder(payment, userId, page, merchant.Id, now, Origin: target);
        PaymentSaved record = await store.ReadAsync(key, reference, ct) switch
        {
            MissingOrder => await store.CreateAsync(key, candidate, ct),
            SavedOrder found when found.Order.Payment with { Receipt = payment.Receipt } == payment
                && found.Order.Merchant == merchant.Id && found.Order.UserId == userId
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
                await ConfirmAsync(key, found, ct) switch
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
            AppValidation.IsField(reference) && await store.ReadAsync(key, reference, token) is SavedOrder found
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
        var reference = notice.Payment.Reference;
        using var lease = await gates.AcquireAsync(key.Id + "/" + reference, ct);
        return await store.ReadAsync(key, reference, ct) switch
        {
            SavedOrder found when found.Order.Payment == notice.Payment && found.Order.Merchant == merchant.Id
                && found.Order.Session.Length != 0 && found.Order.Session == notice.Session => await ConfirmAsync(key, found, ct),
            SavedOrder or MissingOrder => HostingError.Conflict(),
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> ConfirmAsync(AppKey key, SavedOrder stored, CancellationToken ct)
    {
        if (stored.Order.Applied)
        {
            return new HostingSuccess();
        }

        PaymentSaved confirmed = stored.Order.Confirmed
            ? stored
            : await store.SaveAsync(key, stored, stored.Order with { Confirmed = true }, ct);
        return confirmed switch
        {
            SavedOrder record => await ApplyAsync(key, record, ct),
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> ApplyAsync(AppKey key, SavedOrder record, CancellationToken ct)
    {
        var order = record.Order;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var separator = order.Page.IndexOf('?');
        if (separator >= 0)
        {
            AppRequestReader.ReadQuery(order.Page[separator..], fields);
        }

        var path = PathString.FromUriComponent(separator < 0 ? order.Page : order.Page[..separator]).Value!;
        var request = new AppRequest("POST", path, "", fields,
            new Dictionary<string, string>(StringComparer.Ordinal), "", order.UserId, Payment: order.Payment,
            Host: order.Origin?.Host ?? "", PathBase: order.Origin?.PathBase ?? "");
        return await apps.ExecuteAsync(key, request, null, ct) switch
        {
            AppExecution { Reply: { Status: 200, Format: "text", Body: "accepted" } } =>
                await store.SaveAsync(key, record, order with { Applied = true }, ct) switch
                {
                    SavedOrder => new HostingSuccess(),
                    HostingError error => error,
                },
            AppExecution => new HostingError(409, "payment_pending", "Payment received. The application must confirm this receipt."),
            HostingError error => error,
        };
    }

    public void Dispose() => gates.Dispose();
}
