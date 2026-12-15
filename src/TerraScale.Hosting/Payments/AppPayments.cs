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
public delegate ValueTask<CheckoutCreated> CreateCheckout(CheckoutOrder order, CancellationToken ct);
public delegate PaymentEvent ReadPaymentEvent(string body, string signature);
public sealed record AppMerchant(string Id, string Mode, CreateCheckout? Open, ReadPaymentEvent? Verify);
public sealed class AppMerchantDirectory(Func<AppKey, AppMerchant?> resolve)
{
    public AppMerchant? For(AppKey key) => resolve(key);
    public static AppMerchantDirectory Disabled { get; } = new(_ => null);
    public static AppMerchantDirectory Local { get; } = new(_ => new AppMerchant("local", "local", null, null));
}

public sealed class AppPayments(
    AppMerchantDirectory merchants, PaymentStore store, AppService apps, TimeProvider time) : IDisposable
{
    private readonly KeyedGatePool gates = new();

    internal AppMerchant? Merchant(AppKey key) => merchants.For(key);

    internal async ValueTask<CheckoutResult> StartAsync(AppKey key, AppMerchant merchant, string userId, string page,
        string reference, string currency, int amount, CheckoutReturn target, CancellationToken ct)
    {
        using var lease = await gates.AcquireAsync(key.Id + "/" + reference, ct);
        var payment = new AppPayment(reference, Guid.NewGuid().ToString("N"), amount, currency, merchant.Mode);
        var candidate = new CheckoutOrder(payment, userId, page, merchant.Id, time.GetUtcNow(), Origin: target);
        PaymentSaved record = await store.ReadAsync(key, reference, ct) switch
        {
            MissingOrder => await store.CreateAsync(key, candidate, ct),
            SavedOrder found when found.Order.Payment with { Receipt = payment.Receipt } == payment
                && found.Order.Merchant == merchant.Id && found.Order.UserId == userId && found.Order.Page == page
                && (found.Order.Origin is null || found.Order.Origin == target) => found,
            SavedOrder => HostingError.Conflict(),
            HostingError error => error,
        };
        return record switch
        {
            SavedOrder found when found.Order.Confirmed || merchant.Mode == "local" =>
                await ConfirmAsync(key, found, ct) switch
                {
                    HostingSuccess => new CheckoutRedirect(page),
                    HostingError error => error,
                },
            SavedOrder found when merchant.Open is not null && time.GetUtcNow() - found.Order.Created < TimeSpan.FromHours(23) =>
                await merchant.Open(found.Order, ct) switch
                {
                    CheckoutOpened opened => await RedirectAsync(key, found, opened, ct),
                    HostingError error => error,
                },
            SavedOrder => new HostingError(409, "checkout_expired", "Ask the merchant to review this order before paying again."),
            HostingError error => error,
        };
    }

    private async ValueTask<CheckoutResult> RedirectAsync(AppKey key, SavedOrder record, CheckoutOpened target, CancellationToken ct)
    {
        if (target.Session.Length is 0 or > 255 || !Uri.TryCreate(target.Location, UriKind.Absolute, out var destination)
            || destination.Scheme != Uri.UriSchemeHttps || !destination.IsDefaultPort
            || destination.UserInfo.Length != 0 || destination.Host != "checkout.stripe.com")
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

    internal async ValueTask<HostingResult> ReceiveAsync(AppKey key, AppMerchant merchant, string body, string signature,
        CancellationToken ct)
    {
        if (merchant.Verify is null)
        {
            return HostingError.Missing();
        }
        return merchant.Verify(body, signature) switch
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
        var path = PathString.FromUriComponent(order.Page.Split('?', 2)[0]).Value!;
        var request = new AppRequest("POST", path, "", new Dictionary<string, string>(StringComparer.Ordinal),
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
