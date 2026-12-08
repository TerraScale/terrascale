using Stripe;

namespace TerraScale.Server.Features.Billing;

public sealed record StripeSubscriptionAnswer(
    string SubscriptionId,
    string? CustomerId,
    string? UserId,
    string? Status,
    string? PriceId,
    string? PlanSlug,
    DateTimeOffset? CurrentPeriodEnd,
    bool CancelAtPeriodEnd,
    DateTimeOffset? SubscriptionCreated,
    DateTimeOffset AnsweredAt);

public sealed record StripeSubscriptionsListed(IReadOnlyList<StripeSubscriptionAnswer> Items, bool Complete);

public readonly record struct StripeSubscriptionMissing(string SubscriptionId, bool CustomerVisible);

public readonly union ListSubscriptionsOutcome(StripeSubscriptionsListed, StripeNotConfigured, StripeApiFailure);

public readonly union GetSubscriptionOutcome(StripeSubscriptionAnswer, StripeSubscriptionMissing, StripeNotConfigured, StripeApiFailure);

public sealed partial class StripeAdapter
{
    private const int ListPageSize = 100;

    public async ValueTask<ListSubscriptionsOutcome> ListCustomerSubscriptionsAsync(string customerId, CancellationToken cancellationToken)
    {
        if (_client is not { } client)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        try
        {
            var listed = await new SubscriptionService(client).ListAsync(
                new SubscriptionListOptions { Customer = customerId, Status = "all", Limit = ListPageSize },
                cancellationToken: cancellationToken);
            var answeredAt = AnsweredAt(listed.StripeResponse);
            return new StripeSubscriptionsListed([.. listed.Data.Select(subscription => ToAnswer(subscription, answeredAt))], !listed.HasMore);
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return new StripeApiFailure($"Stripe request failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }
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
            return ToAnswer(subscription, AnsweredAt(subscription.StripeResponse));
        }
        catch (StripeException ex) when (IsMissing(ex))
        {
            return new StripeSubscriptionMissing(subscriptionId, await CustomerVisibleAsync(client, customerId, cancellationToken));
        }
        catch (StripeException ex)
        {
            return ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return new StripeApiFailure($"Stripe request failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }
    }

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
            return customer.Id == id;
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
    }

    private StripeApiFailure UnverifiedMissing(string subscriptionId)
    {
        LogUnverifiedMissing(logger, subscriptionId);
        return new StripeApiFailure(
            $"Stripe has no subscription '{subscriptionId}' for this key and does not show its customer either, so the key, its mode or its account may be wrong. The account is kept until Stripe confirms the subscription ended.");
    }

    private DateTimeOffset AnsweredAt(StripeResponse? response) =>
        response is { Date: { } date } ? date.ToUniversalTime() : timeProvider.GetUtcNow();

    private static StripeSubscriptionAnswer ToAnswer(Subscription subscription, DateTimeOffset answeredAt)
    {
        var parsed = FromSubscription(
            new VerifiedStripeEvent(subscription.Id, string.Empty, default, null, null, null, null, null, null, null, null),
            subscription);
        return new StripeSubscriptionAnswer(
            subscription.Id,
            parsed.CustomerId,
            parsed.UserId,
            parsed.Status,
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
