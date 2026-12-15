using System.Globalization;
using Stripe;

namespace TerraScale.Server.Features.Billing;

internal sealed record UsageCharge(
    string Key, string Subscription, string Customer, string User, string Plan, string Period,
    long Requests, long ByteHours, long Cents, DateTimeOffset Created)
{
    public DateTimeOffset Start => DateTimeOffset.ParseExact(Period + "-01", "yyyy-MM-dd",
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    public DateTimeOffset End => Start.AddMonths(1).AddSeconds(-1);

    private decimal GiBMonths => ByteHours / 1073741824m / (24 * DateTime.DaysInMonth(Start.Year, Start.Month));

    public string Description => Plan == "pro"
        ? ByteHours == 0
            ? FormattableString.Invariant($"TerraScale Pro · {Period} UTC · {Requests:N0} extra database operations at $0.75/M")
            : Requests == 0
                ? FormattableString.Invariant($"TerraScale Pro · {Period} UTC · {GiBMonths:N6} extra GiB-month at $1.00/GiB-month")
                : FormattableString.Invariant($"TerraScale Pro · {Period} UTC · {Requests:N0} extra database operations at $0.75/M and {GiBMonths:N6} extra GiB-month at $1.00/GiB-month")
        : FormattableString.Invariant($"TerraScale Enterprise · {Period} UTC · {Requests:N0} database operations at $0.65/M and {GiBMonths:N6} GiB-month at $0.80/GiB-month");
}

internal readonly record struct UsagePosted(string Item);
internal readonly record struct UsageReview(string Reason);
internal readonly union UsagePostOutcome(UsagePosted, UsageReview, StripeApiFailure, StripeNotConfigured);

public sealed partial class StripeAdapter
{
    private const long MaxProUsageCents = 100_000 + (PlanInfo.ProMaxAuthorizedStorageBytes / 1_073_741_824L - 50) * PlanInfo.ProExtraGiBMonthCents;

    private static bool IsEnterprisePrice(Price price) =>
        price is { LookupKey: "terrascale_enterprise_999_usd_monthly", Currency: "usd", UnitAmount: 99_900,
            Recurring: { Interval: "month", IntervalCount: 1, UsageType: "licensed" } };

    private bool MatchesUsage(Subscription? subscription, UsageCharge charge)
    {
        if (subscription is not { Status: "active", Currency: "usd", PauseCollection: null,
                Items: { HasMore: false, Data: [{ Quantity: 1, Price: { Currency: "usd",
                    Recurring: { Interval: "month", IntervalCount: 1, UsageType: "licensed" } } price }] } }
            || subscription.Id != charge.Subscription || subscription.CustomerId != charge.Customer
            || Metadata(subscription.Metadata, UserIdMetadataKey) != charge.User)
        {
            return false;
        }

        return (charge.Plan == "pro" && price.Id == config.Stripe.ProPriceId && price.UnitAmount == 2900
                && charge.Cents <= MaxProUsageCents)
            || (charge.Plan == "enterprise" && price.UnitAmount == 99_900
                && (IsEnterprisePrice(price) || price.Id == config.Stripe.EnterprisePriceId));
    }

    internal async ValueTask<UsagePostOutcome> PostUsageAsync(UsageCharge charge, CancellationToken ct)
    {
        if (!config.AutomaticUsageBilling || _client is not { } client)
        {
            return new StripeNotConfigured("Automatic billing disabled.");
        }
        if (charge.Cents is <= 0 or > 99_999_999 || charge.End >= timeProvider.GetUtcNow())
        {
            return new UsageReview("Invalid amount or open billing month.");
        }

        try
        {
            var items = new InvoiceItemService(client);
            var options = new InvoiceItemListOptions { Customer = charge.Customer, Limit = 100 };
            var pages = 0;
            while (true)
            {
                var page = await ReadAsync(() => items.ListAsync(options, cancellationToken: ct));
                if (page?.Data is not { } rows)
                {
                    return new StripeApiFailure("Incomplete invoice item list.");
                }
                foreach (var item in rows)
                {
                    if (Metadata(item.Metadata, "terraScaleUsage") == charge.Key)
                    {
                        return ValidateItem(item, charge);
                    }
                }
                if (!page.HasMore)
                {
                    break;
                }
                if (++pages >= MaxListPages || rows.Count == 0 || rows[^1].Id is not { Length: > 0 } cursor)
                {
                    return new UsageReview("Invoice history inspection incomplete.");
                }
                options.StartingAfter = cursor;
            }

            var current = await ReadAsync(() => new SubscriptionService(client).GetAsync(charge.Subscription, cancellationToken: ct));
            if (!MatchesUsage(current, charge))
            {
                return new UsageReview("Subscription owner, status or rate changed.");
            }
            if (timeProvider.GetUtcNow() - charge.Created >= TimeSpan.FromHours(23))
            {
                return new UsageReview("Unconfirmed invoice item outside automatic retry window.");
            }

            var create = new InvoiceItemCreateOptions
            {
                Customer = charge.Customer,
                Subscription = charge.Subscription,
                Currency = "usd",
                Amount = charge.Cents,
                Description = charge.Description,
                Discountable = false,
                Period = new InvoiceItemPeriodOptions { Start = charge.Start.UtcDateTime, End = charge.End.UtcDateTime },
                Metadata = new Dictionary<string, string>
                {
                    ["terraScaleUsage"] = charge.Key,
                    ["subscription"] = charge.Subscription,
                    ["period"] = charge.Period,
                    ["plan"] = charge.Plan,
                    ["requests"] = charge.Requests.ToString(CultureInfo.InvariantCulture),
                    ["byteHours"] = charge.ByteHours.ToString(CultureInfo.InvariantCulture),
                },
            };
            var created = await ReadAsync(() => items.CreateAsync(create,
                new RequestOptions { IdempotencyKey = "terrascale-usage-" + charge.Key }, ct));
            return ValidateItem(created, charge);
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe usage request timed out.");
        }
    }

    private static UsagePostOutcome ValidateItem(InvoiceItem? item, UsageCharge charge) =>
        item is { Id: { Length: > 0 } id, Currency: "usd" }
            && item.CustomerId == charge.Customer && item.Amount == charge.Cents
            && Metadata(item.Metadata, "terraScaleUsage") == charge.Key
            && Metadata(item.Metadata, "subscription") == charge.Subscription
            ? new UsagePosted(id)
            : new UsageReview("Invoice item requires reconciliation.");
}
