using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public readonly record struct CustomerLinked(SubscriptionInfo Subscription);

public readonly record struct CustomerCarriedElsewhere(string CustomerId);

public readonly union CustomerLinkOutcome(CustomerLinked, CustomerCarriedElsewhere, BillingNotFound, BillingStorageError);

public readonly record struct AccountCustomers(IReadOnlyList<string> CustomerIds);

public readonly union AccountCustomersOutcome(AccountCustomers, BillingStorageError);

public readonly record struct CheckoutRecorded;

public readonly union CheckoutRecordOutcome(CheckoutRecorded, BillingStorageError);

public sealed partial class BillingStore
{
    private const string CheckoutOpenedEvent = "terrascale.checkout.opened";
    private const string CustomerLinkedEvent = "terrascale.customer.linked";
    private const string CheckoutRowPrefix = "TSCHK_";
    private const string CustomerRowPrefix = "TSCUS_";

    public async ValueTask<CustomerLinkOutcome> SetStripeCustomerIdAsync(
        string userId,
        string stripeCustomerId,
        string? replacedCustomerId,
        CancellationToken cancellationToken)
    {
        var account = await EnsureSubscriptionDocAsync(userId, cancellationToken);
        return account switch
        {
            StoredDocument doc when OptionalString(doc.Data, "stripe_customer_id") == stripeCustomerId => await LinkedAsync(userId, [stripeCustomerId], doc, null, cancellationToken),
            StoredDocument doc => await LinkSoleCarrierAsync(userId, doc, stripeCustomerId, replacedCustomerId, cancellationToken),
            BillingNotFound nf => nf,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<CustomerLinkOutcome> LinkSoleCarrierAsync(
        string userId,
        StoredDocument account,
        string customerId,
        string? replacedCustomerId,
        CancellationToken cancellationToken)
    {
        var carriers = await CustomerCarriersAsync(userId, customerId, cancellationToken);
        string[] linked = [.. new[] { replacedCustomerId, OptionalString(account.Data, "stripe_customer_id"), customerId }.OfType<string>().Distinct(StringComparer.Ordinal)];
        return carriers switch
        {
            CustomerSoleCarrier => await LinkedAsync(userId, linked, account, customerId, cancellationToken),
            CustomerShared => new CustomerCarriedElsewhere(customerId),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<CustomerLinkOutcome> LinkedAsync(
        string userId,
        IReadOnlyList<string> customers,
        StoredDocument account,
        string? write,
        CancellationToken cancellationToken)
    {
        foreach (var customer in customers)
        {
            if (await InsertLinkRowAsync(CustomerRow(userId, customer), cancellationToken) is { } failed)
            {
                return failed;
            }
        }

        var stored = write is { } customerId
            ? await WriteCustomerIdAsync(userId, account.Id, customerId, cancellationToken)
            : await GetSubscriptionAsync(userId, cancellationToken);
        return stored switch
        {
            SubscriptionInfo info => new CustomerLinked(info),
            BillingNotFound nf => nf,
            BillingStorageError s => s,
        };
    }

    public ValueTask<CheckoutRecordOutcome> RecordCheckoutOpenedAsync(
        string userId,
        string customerId,
        string sessionId,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        var eventId = $"{CheckoutRowPrefix}{RowHash(sessionId)}";
        if (_cache.IsKnownProcessedEvent(eventId))
        {
            return ValueTask.FromResult<CheckoutRecordOutcome>(new CheckoutRecorded());
        }

        return RecordCheckoutOpenedSlowAsync(eventId, userId, customerId, sessionId, expiresAt, cancellationToken);
    }

    private async ValueTask<CheckoutRecordOutcome> RecordCheckoutOpenedSlowAsync(
        string eventId,
        string userId,
        string customerId,
        string sessionId,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        var row = new EventRow(
            eventId,
            CheckoutOpenedEvent,
            timeProvider.GetUtcNow().ToUnixTimeSeconds(),
            null,
            customerId,
            userId,
            null,
            expiresAt,
            null,
            null,
            null,
            false);
        var payload = BuildObject(writer =>
        {
            writer.WriteString("source", "checkout_session");
            writer.WriteString("session_id", sessionId);
            writer.WriteString("expires_at", expiresAt);
        });
        return await InsertLinkRowAsync(row, payload, cancellationToken) is { } failed ? failed : new CheckoutRecorded();
    }

    public async ValueTask<AccountCustomersOutcome> AccountCustomersAsync(string userId, DateTimeOffset? storedBefore, CancellationToken cancellationToken)
    {
        var account = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return account switch
        {
            StoredDocument doc => await RowCustomersAsync(userId, AccountCustomer(doc), storedBefore, cancellationToken),
            BillingNotFound => await RowCustomersAsync(userId, null, storedBefore, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<AccountCustomersOutcome> RowCustomersAsync(string userId, string? documentCustomer, DateTimeOffset? storedBefore, CancellationToken cancellationToken)
    {
        var rows = await ReadEventDocumentsAsync(Eq(RowUserField, userId), cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> docs => new AccountCustomers(
            [
                .. docs
                    .Where(doc => storedBefore is not { } cutoff || doc.CreatedAt < cutoff
                        || doc.Id.StartsWith(CheckoutRowPrefix, StringComparison.Ordinal) || doc.Id.StartsWith(CustomerRowPrefix, StringComparison.Ordinal))
                    .Select(static doc => OptionalString(doc.Data, RowCustomerField))
                    .Prepend(documentCustomer)
                    .OfType<string>()
                    .Distinct(StringComparer.Ordinal),
            ]),
            BillingStorageError s => s,
        };
    }

    private static EventRow CustomerRow(string userId, string customerId) =>
        new($"{CustomerRowPrefix}{RowHash(userId, customerId)}", CustomerLinkedEvent, 0, null, customerId, userId, null, null, null, null, null, false);

    private ValueTask<BillingStorageError?> InsertLinkRowAsync(EventRow row, CancellationToken cancellationToken) =>
        InsertLinkRowAsync(row with { Created = timeProvider.GetUtcNow().ToUnixTimeSeconds() }, BuildObject(writer =>
        {
            writer.WriteString("source", "customer_link");
            WriteOptional(writer, RowCustomerField, row.CustomerId);
        }), cancellationToken);

    private async ValueTask<BillingStorageError?> InsertLinkRowAsync(EventRow row, JsonElement payload, CancellationToken cancellationToken)
    {
        if (_cache.IsKnownProcessedEvent(row.EventId))
        {
            return null;
        }

        var knownEventsEpoch = _cache.CaptureKnownEventsEpoch();
        var inserted = await engine.InsertDocumentAsync(Db, BillingEventsCol, EventDocument(row, payload), row.EventId, cancellationToken);
        switch (inserted)
        {
            case StoredDocument:
            case UniqueConstraintFailure:
                _cache.RememberProcessedEvent(row.EventId, knownEventsEpoch);
                return null;
            case ForeignKeyFailure fk:
                return Failed(fk);
            case CollectionNotFound nf:
                return Failed(nf);
            case DocumentNotFound dnf:
                return Failed(dnf);
            case EngineValidationFailure v:
                return Failed(v);
            case StorageFailure s:
                return Failed(s);
            default:
                return new BillingStorageError("Unexpected billing storage outcome.");
        }
    }

    private async ValueTask<AccountSourcesOutcome> SharedThenBridgedAsync(string userId, AccountSources sources, CancellationToken cancellationToken)
    {
        var shared = await SharedCustomersAsync(userId, SharedCandidates(userId, sources), cancellationToken);
        return shared switch
        {
            SharedCustomers found => await BridgedAsync(userId, sources with { Shared = found.CustomerIds, Sole = found.SoleCustomerIds }, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private static string[] SharedCandidates(string userId, AccountSources sources)
    {
        var groups = sources.Rows
            .Where(static row => row.SubscriptionId is not null)
            .GroupBy(static row => row.SubscriptionId!, StringComparer.Ordinal)
            .ToArray();
        if (AccountCustomer(sources.Account) is { } customer)
        {
            return groups.Any(group => group.All(static row => row.UserId is null) && group.Any(row => row.CustomerId == customer)) ? [customer] : [];
        }

        return
        [
            .. groups
                .Where(group => group.Any(row => row.UserId == userId))
                .Select(static group => group.Select(static row => row.CustomerId).FirstOrDefault(static id => id is not null))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal),
        ];
    }

    private async ValueTask<EventUserOutcome> UnlabelledEventUserAsync(string subscriptionId, string customerId, CancellationToken cancellationToken)
    {
        var held = await RowHolderAsync(subscriptionId, cancellationToken);
        return held switch
        {
            EventUser { UserId: not null } holder => holder,
            EventUser => await NamedOrSoleCarrierAsync(subscriptionId, customerId, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<EventUserOutcome> NamedOrSoleCarrierAsync(string subscriptionId, string customerId, CancellationToken cancellationToken)
    {
        var named = await FindSubscriptionDocAsync("stripe_subscription_id", subscriptionId, cancellationToken);
        return named switch
        {
            StoredDocument doc => new EventUser(OptionalString(doc.Data, "user_id")),
            BillingNotFound => await SoleCarrierAsync(customerId, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private ValueTask<EventUserOutcome> RowHolderAsync(string subscriptionId, CancellationToken cancellationToken) =>
        LatestRowUserAsync(Eq(RowSubscriptionField, subscriptionId), cancellationToken);

    private async ValueTask<EventUserOutcome> SoleCarrierAsync(string customerId, CancellationToken cancellationToken)
    {
        var first = await FirstCarrierAsync(customerId, cancellationToken);
        return first switch
        {
            EventUser { UserId: { } candidate } => await SoleOrSharedAsync(candidate, customerId, cancellationToken),
            EventUser none => none,
            BillingStorageError s => s,
        };
    }

    private async ValueTask<EventUserOutcome> SoleOrSharedAsync(string candidate, string customerId, CancellationToken cancellationToken)
    {
        var carriers = await CustomerCarriersAsync(candidate, customerId, cancellationToken);
        return carriers switch
        {
            CustomerSoleCarrier => new EventUser(candidate),
            CustomerShared => new EventUser(null, SharedCustomer: true),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<EventUserOutcome> FirstCarrierAsync(string customerId, CancellationToken cancellationToken)
    {
        var account = await FindSubscriptionDocAsync("stripe_customer_id", customerId, cancellationToken);
        return account switch
        {
            StoredDocument doc => new EventUser(OptionalString(doc.Data, "user_id")),
            BillingNotFound => await LatestRowUserAsync(Eq(RowCustomerField, customerId), cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<EventUserOutcome> LatestRowUserAsync(FilterNode filter, CancellationToken cancellationToken)
    {
        var docs = await ReadEventDocumentsAsync(
            new FilterNode(FilterOperator.And, Children: [filter, NotNull(RowUserField)]),
            cancellationToken);
        return docs switch
        {
            IReadOnlyList<StoredDocument> items => new EventUser(LatestAttributedUser(items)),
            BillingStorageError s => s,
        };
    }

    private static string? LatestAttributedUser(IReadOnlyList<StoredDocument> items)
    {
        EventRow? best = null;
        for (var i = 0; i < items.Count; i++)
        {
            if (RowFromDocument(items[i]) is { UserId: { Length: > 0 } } row
                && (best is null || CompareEventPrecedence(row, best) > 0))
            {
                best = row;
            }
        }

        return best?.UserId;
    }
}
