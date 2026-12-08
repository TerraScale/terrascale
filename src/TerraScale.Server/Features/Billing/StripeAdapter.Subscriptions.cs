using System.Net;
using Stripe;

namespace TerraScale.Server.Features.Billing;

public sealed record StripeSubscriptionAnswer(
    string SubscriptionId,
    string? CustomerId,
    string? UserId,
    string Status,
    string? PriceId,
    string? PlanSlug,
    DateTimeOffset? CurrentPeriodEnd,
    bool CancelAtPeriodEnd,
    DateTimeOffset? SubscriptionCreated,
    DateTimeOffset AnsweredAt);

public readonly record struct StripeSubscriptionsListed(IReadOnlyList<StripeSubscriptionAnswer> Items);

public readonly record struct StripeSubscriptionMissing(string SubscriptionId, bool CustomerVisible);

public readonly record struct StripeOwnerFailure(string Reason);

public readonly union ListSubscriptionsOutcome(StripeSubscriptionsListed, StripeOwnerFailure, StripeNotConfigured, StripeApiFailure);

public readonly union GetSubscriptionOutcome(StripeSubscriptionAnswer, StripeSubscriptionMissing, StripeOwnerFailure, StripeNotConfigured, StripeApiFailure);

public sealed partial class StripeAdapter
{
    private const int ListPageSize = 100;

    private const string UnusableAnswer = "Stripe answered with something that is not a usable subscription answer";

    private static readonly string[] KnownStatuses =
        ["active", "trialing", "past_due", "unpaid", "paused", "canceled", "incomplete", "incomplete_expired"];

    private readonly record struct ListCursor(string? After, IReadOnlyList<StripeSubscriptionAnswer> Collected);

    private readonly union ListStep(ListCursor, StripeSubscriptionsListed, StripeOwnerFailure);

    public async ValueTask<ListSubscriptionsOutcome> ListCustomerSubscriptionsAsync(string customerId, CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        try
        {
            return await ListPagesAsync(new SubscriptionService(client), customerId, new ListCursor(null, []), cancellationToken);
        }
        catch (StripeException ex) when (OwnerSpecific(ex))
        {
            return new StripeOwnerFailure(Describe(ex));
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }
        catch (NullReferenceException)
        {
            return new StripeOwnerFailure(UnusableAnswer);
        }
    }

    private static async ValueTask<ListSubscriptionsOutcome> ListPagesAsync(
        SubscriptionService service,
        string customerId,
        ListCursor cursor,
        CancellationToken cancellationToken)
    {
        var listed = await service.ListAsync(
            new SubscriptionListOptions { Customer = customerId, Status = "all", Limit = ListPageSize, StartingAfter = cursor.After },
            cancellationToken: cancellationToken);
        return NextListStep(listed, customerId, cursor) switch
        {
            ListCursor next => await ListPagesAsync(service, customerId, next, cancellationToken),
            StripeSubscriptionsListed done => done,
            StripeOwnerFailure refused => refused,
        };
    }

    private static ListStep NextListStep(StripeList<Subscription>? listed, string customerId, ListCursor cursor)
    {
        if (listed is not { Data: { } data, StripeResponse: { Date: { } date } }
            || !data.All(subscription => Usable(subscription, null, customerId))
            || (listed.HasMore && data.Count == 0))
        {
            return new StripeOwnerFailure(UnusableAnswer);
        }

        var collected = (IReadOnlyList<StripeSubscriptionAnswer>)[.. cursor.Collected, .. data.Select(subscription => ToAnswer(subscription, date.ToUniversalTime()))];
        return listed.HasMore
            ? data[^1].Id == cursor.After ? new StripeOwnerFailure(UnusableAnswer) : new ListCursor(data[^1].Id, collected)
            : new StripeSubscriptionsListed(collected);
    }

    public async ValueTask<GetSubscriptionOutcome> GetSubscriptionAsync(string subscriptionId, string? customerId, CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        try
        {
            var subscription = await new SubscriptionService(client).GetAsync(subscriptionId, cancellationToken: cancellationToken);
            return subscription is { StripeResponse.Date: { } date } && Usable(subscription, subscriptionId, null)
                ? ToAnswer(subscription, date.ToUniversalTime())
                : new StripeOwnerFailure(UnusableAnswer);
        }
        catch (StripeException ex) when (IsMissing(ex))
        {
            return new StripeSubscriptionMissing(subscriptionId, await CustomerVisibleAsync(client, customerId, cancellationToken));
        }
        catch (StripeException ex) when (OwnerSpecific(ex))
        {
            return new StripeOwnerFailure(Describe(ex));
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }
        catch (NullReferenceException)
        {
            return new StripeOwnerFailure(UnusableAnswer);
        }
    }

    private static bool Usable(Subscription? subscription, string? askedId, string? askedCustomer) =>
        subscription is { Id: { Length: > 0 } id, Status: { } status }
        && (askedId is null || id == askedId)
        && (askedCustomer is null || subscription.CustomerId == askedCustomer)
        && KnownStatuses.Contains(status, StringComparer.Ordinal);

    private static bool OwnerSpecific(StripeException ex) =>
        (int)ex.HttpStatusCode is >= 400 and < 500 and not 401 and not 403 and not 429
        || (int)ex.HttpStatusCode is >= 200 and < 300;

    private static bool IsMissing(StripeException ex) =>
        ex.StripeError is { Code: "resource_missing" };

    private static async ValueTask<bool> CustomerVisibleAsync(StripeClient client, string? customerId, CancellationToken cancellationToken)
    {
        if (customerId is not { Length: > 0 } id)
        {
            return false;
        }

        try
        {
            var customer = await new CustomerService(client).GetAsync(id, cancellationToken: cancellationToken);
            return customer?.Id == id;
        }
        catch (StripeException)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (NullReferenceException)
        {
            return false;
        }
    }

    private StripeApiFailure UnverifiedMissing(string subscriptionId)
    {
        LogUnverifiedMissing(logger, subscriptionId);
        return new StripeApiFailure(
            $"Stripe has no subscription '{subscriptionId}' for this key and does not show its customer either, so the key, its mode or its account may be wrong. The account is kept until Stripe confirms the subscription ended.");
    }

    private static StripeApiFailure ToApiFailure(StripeException ex) => new(Describe(ex));

    private static StripeApiFailure TransportFailure(HttpRequestException ex) =>
        new($"Stripe request failed: {ex.HttpRequestError}{(ex.StatusCode is { } status ? $" (HTTP {(int)status})" : string.Empty)}");

    private static string Describe(StripeException ex)
    {
        var status = (int)ex.HttpStatusCode;
        return ex.StripeError is { Code: { Length: > 0 and <= 64 } code } && code.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')
            ? $"Stripe answered HTTP {status} with error code {code}"
            : ex.HttpStatusCode == HttpStatusCode.OK
                ? "Stripe answered HTTP 200 with a body that is not a Stripe object"
                : $"Stripe answered HTTP {status} without a Stripe error code";
    }

    private static StripeSubscriptionAnswer ToAnswer(Subscription subscription, DateTimeOffset answeredAt)
    {
        var parsed = FromSubscription(
            new VerifiedStripeEvent(subscription.Id, string.Empty, default, null, null, null, null, null, null, null, null),
            subscription);
        return new StripeSubscriptionAnswer(
            subscription.Id,
            parsed.CustomerId,
            parsed.UserId,
            subscription.Status,
            parsed.PriceId,
            parsed.PlanSlug,
            parsed.CurrentPeriodEnd,
            parsed.CancelAtPeriodEnd == true,
            parsed.SubscriptionCreated,
            answeredAt);
    }

    [LoggerMessage(EventId = 7632, Level = LogLevel.Error, Message = "Stripe answered that subscription {SubscriptionId} does not exist and the key cannot see its customer either; the key, its test or live mode, or its Stripe account may be wrong, so the subscription is not treated as ended")]
    private static partial void LogUnverifiedMissing(ILogger logger, string subscriptionId);
}
