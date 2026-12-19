using Stripe;
using CheckoutSession = Stripe.Checkout.Session;
using CheckoutSessionExpireOptions = Stripe.Checkout.SessionExpireOptions;
using CheckoutSessionListOptions = Stripe.Checkout.SessionListOptions;
using CheckoutSessionService = Stripe.Checkout.SessionService;

namespace TerraScale.Server.Features.Billing;

public readonly record struct CheckoutSessionOpened(string SessionId, string Url, DateTimeOffset ExpiresAt, bool Reused = false);

public readonly record struct CheckoutSessionsExpired(int Expired, IReadOnlyList<string> LeftUnlabelled);

public readonly union ExpireCheckoutSessionsOutcome(CheckoutSessionsExpired, StripeCustomerNotVisible, StripeOwnerFailure, StripeNotConfigured, StripeApiFailure);

public readonly record struct StripeCustomerUsable;

public readonly record struct StripeCustomerGone;

public readonly union CustomerStandingOutcome(StripeCustomerUsable, StripeCustomerGone, CustomerShared, StripeApiFailure);

public sealed partial class StripeAdapter
{
    private const string OpenSession = "open";

    private static readonly TimeSpan DefaultSessionLife = TimeSpan.FromHours(24);

    private readonly record struct SessionCursor(string? After, int Pages, IReadOnlyList<CheckoutSession> Collected, bool IncludeLatest = false, string? LatestId = null);

    private readonly record struct SessionsListed(IReadOnlyList<CheckoutSession> Items, string? LatestId);

    private readonly union SessionPageStep(SessionCursor, SessionsListed, StripeOwnerFailure);

    private readonly union SessionListOutcome(SessionsListed, StripeCustomerNotVisible, StripeOwnerFailure, StripeNotConfigured, StripeApiFailure);

    private readonly record struct SessionClosed;

    private readonly union SessionExpireOutcome(SessionClosed, StripeApiFailure);

    public async ValueTask<ExpireCheckoutSessionsOutcome> ExpireOpenCheckoutSessionsAsync(
        string customerId,
        string userId,
        bool includeUnlabelled,
        CancellationToken cancellationToken)
    {
        var listed = await ListOpenSessionsAsync(customerId, cancellationToken);
        return listed switch
        {
            SessionsListed sessions => await ExpireOwnedAsync(sessions.Items, userId, includeUnlabelled, cancellationToken),
            StripeCustomerNotVisible hidden => hidden,
            StripeOwnerFailure refused => refused,
            StripeNotConfigured nc => nc,
            StripeApiFailure f => f,
        };
    }

    private async ValueTask<ExpireCheckoutSessionsOutcome> ExpireOwnedAsync(
        IReadOnlyList<CheckoutSession> sessions,
        string userId,
        bool includeUnlabelled,
        CancellationToken cancellationToken)
    {
        var owned = sessions.Where(session => SessionOwner(session) == userId || (SessionOwner(session) is null && includeUnlabelled)).ToArray();
        IReadOnlyList<string> left = [.. sessions.Where(session => SessionOwner(session) is null && !includeUnlabelled).Select(static session => session.Id)];
        foreach (var session in owned)
        {
            var failure = await ExpireSessionAsync(session.Id, cancellationToken) switch
            {
                SessionClosed => (StripeApiFailure?)null,
                StripeApiFailure failed => failed,
            };
            if (failure is { } stop)
            {
                return stop;
            }
        }

        return new CheckoutSessionsExpired(owned.Length, left);
    }

    private static string? SessionOwner(CheckoutSession session) =>
        Metadata(session.Metadata, UserIdMetadataKey) ?? NonEmpty(session.ClientReferenceId);

    private static bool HasForeignSessionOwner(CheckoutSession session, string userId) =>
        (Metadata(session.Metadata, UserIdMetadataKey) is { } metaOwner && metaOwner != userId)
        || (NonEmpty(session.ClientReferenceId) is { } refOwner && refOwner != userId);

    private async ValueTask<SessionListOutcome> ListOpenSessionsAsync(string customerId, CancellationToken cancellationToken, bool includeLatest = false)
    {
        if (_services is not { } services)
        {
            return new StripeNotConfigured("Stripe billing is not configured.");
        }

        try
        {
            return await ListSessionPagesAsync(services.CheckoutSessions, customerId, new SessionCursor(null, 0, [], includeLatest), cancellationToken);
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

    private static async ValueTask<SessionListOutcome> ListSessionPagesAsync(
        CheckoutSessionService service,
        string customerId,
        SessionCursor cursor,
        CancellationToken cancellationToken)
    {
        var options = new CheckoutSessionListOptions { Customer = customerId, Status = cursor.IncludeLatest ? null : OpenSession, Limit = ListPageSize, StartingAfter = cursor.After };
        var listed = await ReadAsync(() => service.ListAsync(options, cancellationToken: cancellationToken));
        return NextSessionStep(listed, customerId, cursor) switch
        {
            SessionCursor next => await ListSessionPagesAsync(service, customerId, next, cancellationToken),
            SessionsListed done => done,
            StripeOwnerFailure refused => refused,
        };
    }

    private static SessionPageStep NextSessionStep(StripeList<CheckoutSession>? listed, string customerId, SessionCursor cursor)
    {
        if (listed is not { Data: { } data }
            || data.Any(session => session is not { Id.Length: > 0 } || session.CustomerId != customerId
                || (!cursor.IncludeLatest && session.Status != OpenSession)
                || session.Status is not (OpenSession or "complete" or "expired")
                || (session.Status == OpenSession && session.Mode is not { Length: > 0 }))
            || (listed.HasMore && data.Count == 0))
        {
            return new StripeOwnerFailure("Stripe answered with something that is not a usable checkout session list");
        }

        var seen = cursor.Collected.Select(static session => session.Id).ToHashSet(StringComparer.Ordinal);
        if (data.Any(session => !seen.Add(session.Id)))
        {
            return new StripeOwnerFailure("Stripe answered with something that is not a usable checkout session list");
        }

        if (cursor.IncludeLatest && listed.HasMore)
        {
            return new SessionCursor(null, 0, [], LatestId: data[0].Id);
        }

        var latestId = cursor.IncludeLatest ? data.FirstOrDefault()?.Id : cursor.LatestId;
        IReadOnlyList<CheckoutSession> collected = [.. cursor.Collected, .. data.Where(static session => session.Status == OpenSession)];
        return !listed.HasMore ? new SessionsListed(collected, latestId)
            : cursor.Pages + 1 >= MaxListPages ? new StripeOwnerFailure("Stripe listed more open checkout sessions than one request can check")
            : cursor with { After = data[^1].Id, Pages = cursor.Pages + 1, Collected = collected };
    }

    private async ValueTask<SessionExpireOutcome> ExpireSessionAsync(string sessionId, CancellationToken cancellationToken, bool requireExpired = false)
    {
        if (_services is not { } services)
        {
            return new StripeApiFailure("Stripe billing is not configured.");
        }

        var service = services.CheckoutSessions;
        CheckoutSession? expired;
        try
        {
            expired = await ReadAsync(() => service.ExpireAsync(
                sessionId,
                new CheckoutSessionExpireOptions(),
                new RequestOptions { IdempotencyKey = $"ts-expire-{sessionId}" },
                cancellationToken));
        }
        catch (StripeException ex)
        {
            return await SessionClosedAsync(service, sessionId, requireExpired, cancellationToken) ? new SessionClosed() : ToApiFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            return TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new StripeApiFailure("Stripe request timed out.");
        }

        return Closed(expired, sessionId, requireExpired)
            ? new SessionClosed()
            : await SessionClosedAsync(service, sessionId, requireExpired, cancellationToken)
                ? new SessionClosed()
                : new StripeApiFailure($"Stripe did not confirm that checkout session '{sessionId}' is closed.");
    }

    private static bool Closed(CheckoutSession? session, string sessionId, bool requireExpired) =>
        session is { Id: { } id } && id == sessionId
        && (session.Status == "expired" || (!requireExpired && session.Status == "complete"));

    private static async ValueTask<bool> SessionClosedAsync(CheckoutSessionService service, string sessionId, bool requireExpired, CancellationToken cancellationToken)
    {
        CheckoutSession? found;
        try
        {
            found = await ReadAsync(() => service.GetAsync(sessionId, cancellationToken: cancellationToken));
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

        return Closed(found, sessionId, requireExpired);
    }

    private static async ValueTask<CustomerStandingOutcome> CustomerStandingAsync(
        CustomerService service,
        string customerId,
        string? expectedUserId,
        CancellationToken cancellationToken)
    {
        Customer? customer;
        try
        {
            customer = await ReadAsync(() => service.GetAsync(customerId, cancellationToken: cancellationToken));
        }
        catch (StripeException ex) when (IsMissing(ex))
        {
            return new StripeCustomerGone();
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

        if (customer is not { Id: { } id } || id != customerId)
        {
            return new StripeApiFailure("Stripe answered the customer lookup with something that is not this customer.");
        }

        if (customer.Deleted == true)
        {
            return new StripeCustomerGone();
        }

        if (expectedUserId is { Length: > 0 } owner
            && Metadata(customer.Metadata, UserIdMetadataKey) is { } customerOwner
            && customerOwner != owner)
        {
            return new CustomerShared();
        }

        return new StripeCustomerUsable();
    }

    private DateTimeOffset SessionExpiry(CheckoutSession session) =>
        session.ExpiresAt <= DateTime.UnixEpoch
            ? timeProvider.GetUtcNow() + DefaultSessionLife
            : new DateTimeOffset(DateTime.SpecifyKind(session.ExpiresAt, DateTimeKind.Utc));
}
