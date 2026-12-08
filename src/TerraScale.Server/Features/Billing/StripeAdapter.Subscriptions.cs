using System.Diagnostics.CodeAnalysis;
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

public readonly record struct StripeSubscriptionsListed(IReadOnlyList<StripeSubscriptionAnswer> Items, IReadOnlyList<string> Unrecognized);

public readonly record struct StripeSubscriptionUnrecognized;

public readonly record struct StripeSubscriptionMissing(bool CustomerVisible);

public readonly record struct StripeOwnerFailure(string Reason);

public readonly union ListSubscriptionsOutcome(StripeSubscriptionsListed, StripeOwnerFailure, StripeNotConfigured, StripeApiFailure);

public readonly union GetSubscriptionOutcome(StripeSubscriptionAnswer, StripeSubscriptionUnrecognized, StripeSubscriptionMissing, StripeOwnerFailure, StripeNotConfigured, StripeApiFailure);

public sealed record StripeCustomerSubscription(string SubscriptionId, string? UserId, bool Recognized, bool Ended);

public readonly record struct StripeCustomerSubscriptions(IReadOnlyList<StripeCustomerSubscription> Items);

public readonly record struct StripeCustomerNotVisible(string Reason);

public readonly union CustomerSubscriptionsOutcome(StripeCustomerSubscriptions, StripeCustomerNotVisible, StripeOwnerFailure, StripeNotConfigured, StripeApiFailure);

public sealed partial class StripeAdapter
{
    private const int ListPageSize = 100;

    private const int MaxListPages = 20;

    private const string UnusableAnswer = "Stripe answered with something that is not a usable subscription answer";

    private static readonly string[] KnownStatuses =
        ["active", "trialing", "past_due", "unpaid", "paused", "canceled", "incomplete", "incomplete_expired"];

    private readonly record struct ListedSubscription(Subscription Subscription, DateTimeOffset? AnsweredAt);

    private readonly record struct ListCursor(string? After, int Pages, IReadOnlyList<ListedSubscription> Collected);

    private readonly record struct ListComplete(IReadOnlyList<ListedSubscription> Items);

    private readonly union ListStep(ListCursor, ListComplete, StripeOwnerFailure);

    private readonly union ListAllOutcome(ListComplete, StripeCustomerNotVisible, StripeOwnerFailure, StripeNotConfigured, StripeApiFailure);

    public async ValueTask<ListSubscriptionsOutcome> ListCustomerSubscriptionsAsync(
        string customerId,
        Func<CancellationToken, ValueTask> pace,
        CancellationToken cancellationToken)
    {
        var listed = await ListAllAsync(customerId, pace, cancellationToken);
        return listed switch
        {
            ListComplete complete => Answers(complete.Items),
            StripeCustomerNotVisible hidden => new StripeOwnerFailure(hidden.Reason),
            StripeOwnerFailure refused => refused,
            StripeNotConfigured nc => nc,
            StripeApiFailure f => f,
        };
    }

    public async ValueTask<CustomerSubscriptionsOutcome> ListSubscriptionsBeforeDeletionAsync(string customerId, CancellationToken cancellationToken)
    {
        var listed = await ListAllAsync(customerId, static _ => ValueTask.CompletedTask, cancellationToken);
        return listed switch
        {
            ListComplete complete => new StripeCustomerSubscriptions([.. complete.Items.Select(static item => Standing(item.Subscription))]),
            StripeCustomerNotVisible hidden => hidden,
            StripeOwnerFailure refused => refused,
            StripeNotConfigured nc => nc,
            StripeApiFailure f => f,
        };
    }

    private static StripeCustomerSubscription Standing(Subscription subscription) =>
        new(
            subscription.Id,
            Metadata(subscription.Metadata, UserIdMetadataKey),
            IsKnownStatus(subscription.Status),
            subscription.Status is "canceled" or "incomplete_expired");

    private static ListSubscriptionsOutcome Answers(IReadOnlyList<ListedSubscription> items) =>
        items.Any(static item => item.AnsweredAt is null)
            ? new StripeOwnerFailure(UnusableAnswer)
            : new StripeSubscriptionsListed(
                [
                    .. items
                        .Where(static item => IsKnownStatus(item.Subscription.Status))
                        .Select(static item => ToAnswer(item.Subscription, item.AnsweredAt.GetValueOrDefault())),
                ],
                [.. items.Where(static item => !IsKnownStatus(item.Subscription.Status)).Select(static item => item.Subscription.Id)]);

    private async ValueTask<ListAllOutcome> ListAllAsync(string customerId, Func<CancellationToken, ValueTask> pace, CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        try
        {
            return await ListPagesAsync(new SubscriptionService(client), customerId, pace, new ListCursor(null, 0, []), cancellationToken);
        }
        catch (StripeException ex) when (IsMissing(ex))
        {
            return new StripeCustomerNotVisible(Describe(ex));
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
    }

    private static async ValueTask<ListAllOutcome> ListPagesAsync(
        SubscriptionService service,
        string customerId,
        Func<CancellationToken, ValueTask> pace,
        ListCursor cursor,
        CancellationToken cancellationToken)
    {
        await pace(cancellationToken);
        var options = new SubscriptionListOptions { Customer = customerId, Status = "all", Limit = ListPageSize, StartingAfter = cursor.After };
        var listed = await ReadAsync(() => service.ListAsync(options, cancellationToken: cancellationToken));
        return NextListStep(listed, customerId, cursor) switch
        {
            ListCursor next => await ListPagesAsync(service, customerId, pace, next, cancellationToken),
            ListComplete done => done,
            StripeOwnerFailure refused => refused,
        };
    }

    private static ListStep NextListStep(StripeList<Subscription>? listed, string customerId, ListCursor cursor)
    {
        if (listed is not { Data: { } data }
            || !data.All(subscription => Usable(subscription, null, customerId))
            || (listed.HasMore && data.Count == 0))
        {
            return new StripeOwnerFailure(UnusableAnswer);
        }

        var seen = cursor.Collected.Select(static item => item.Subscription.Id).ToHashSet(StringComparer.Ordinal);
        if (data.Any(subscription => !seen.Add(subscription.Id)))
        {
            return new StripeOwnerFailure(UnusableAnswer);
        }

        var answeredAt = listed.StripeResponse?.Date?.ToUniversalTime();
        IReadOnlyList<ListedSubscription> collected = [.. cursor.Collected, .. data.Select(subscription => new ListedSubscription(subscription, answeredAt))];
        return !listed.HasMore ? new ListComplete(collected)
            : cursor.Pages + 1 >= MaxListPages ? new StripeOwnerFailure(UnusableAnswer)
            : new ListCursor(data[^1].Id, cursor.Pages + 1, collected);
    }

    public async ValueTask<GetSubscriptionOutcome> GetSubscriptionAsync(string subscriptionId, string? customerId, CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        Subscription? subscription;
        try
        {
            subscription = await ReadAsync(() => new SubscriptionService(client).GetAsync(subscriptionId, cancellationToken: cancellationToken));
        }
        catch (StripeException ex) when (IsMissing(ex))
        {
            return new StripeSubscriptionMissing(await CustomerVisibleAsync(client, customerId, cancellationToken));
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

        return Retrieved(subscription, subscriptionId);
    }

    private static GetSubscriptionOutcome Retrieved(Subscription? subscription, string subscriptionId)
    {
        if (!Usable(subscription, subscriptionId, null))
        {
            return new StripeOwnerFailure(UnusableAnswer);
        }

        if (!IsKnownStatus(subscription.Status))
        {
            return new StripeSubscriptionUnrecognized();
        }

        return subscription.StripeResponse?.Date is { } date
            ? ToAnswer(subscription, date.ToUniversalTime())
            : new StripeOwnerFailure(UnusableAnswer);
    }

    private static bool Usable([NotNullWhen(true)] Subscription? subscription, string? askedId, string? askedCustomer) =>
        subscription is { Id: { Length: > 0 } id }
        && (askedId is null || id == askedId)
        && (askedCustomer is null || subscription.CustomerId == askedCustomer);

    private static bool IsKnownStatus(string? status) =>
        status is not null && KnownStatuses.Contains(status, StringComparer.Ordinal);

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

        Customer? customer;
        try
        {
            customer = await ReadAsync(() => new CustomerService(client).GetAsync(id, cancellationToken: cancellationToken));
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

        return customer?.Id == id;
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
