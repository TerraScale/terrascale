namespace TerraScale.Server.Features.Billing;

public sealed partial class StripeReconcileWorker
{
    private readonly record struct OwnerSkipped;

    private readonly record struct OwnerAnswered(int Asked, int Written);

    private readonly record struct OwnerRefused(int Asked, int Written, string Reason, IReadOnlyList<string> Marked);

    private readonly record struct OwnerHalted(int Asked, int Written, string Reason);

    private readonly record struct OwnerStorageFailed(int Asked, string Reason);

    private readonly union OwnerStep(OwnerSkipped, OwnerAnswered, OwnerRefused, OwnerHalted, OwnerStorageFailed);

    private readonly record struct AskAnswered(int Asked, IReadOnlyList<StripeSubscriptionAnswer> Answers);

    private readonly record struct AskRefused(int Asked, IReadOnlyList<StripeSubscriptionAnswer> Answers, string Reason);

    private readonly record struct AskHalted(int Asked, IReadOnlyList<StripeSubscriptionAnswer> Answers, string Reason);

    private readonly union AskOutcome(AskAnswered, AskRefused, AskHalted);

    private async ValueTask<OwnerStep> GuardedOwnerStepAsync(PendingOwner pending, CancellationToken cancellationToken)
    {
        try
        {
            var planned = await billingStore.PlanReconcileAsync(pending.UserId, cancellationToken);
            return planned switch
            {
                ReconcileOwner owner when PriorityOf(owner, pending.From, pending.To) is not null => await ReconcileOwnerAsync(owner, cancellationToken),
                ReconcileOwner => new OwnerSkipped(),
                ReconcileOwnerGone gone => await SweepGoneAsync(gone, cancellationToken),
                BillingStorageError s => new OwnerStorageFailed(0, s.Message),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogOwnerCrashed(logger, pending.UserId, ex);
            return new OwnerRefused(0, 0, Unexpected(ex), []);
        }
    }

    private async ValueTask<OwnerStep> SweepGoneAsync(ReconcileOwnerGone gone, CancellationToken cancellationToken)
    {
        if (gone.CheckoutCustomers.Count == 0 || _goneSwept.ContainsKey(gone.UserId))
        {
            return new OwnerSkipped();
        }

        var swept = await deletedAccounts.SweepAsync(gone.UserId, gone.CheckoutCustomers, PaceAsync, cancellationToken);
        return swept switch
        {
            DeletedAccountSwept done => SweptGone(gone.UserId, done),
            DeletedAccountNotDeleted => new OwnerSkipped(),
            DeletedAccountRefused refused => new OwnerRefused(refused.Asked, 0, refused.Reason, []),
            DeletedAccountHalted halted => new OwnerHalted(halted.Asked, 0, halted.Reason),
            DeletedAccountStorageFailed failed => new OwnerStorageFailed(0, failed.Reason),
        };
    }

    private OwnerAnswered SweptGone(string userId, DeletedAccountSwept done)
    {
        _goneSwept[userId] = timeProvider.GetUtcNow();
        return new OwnerAnswered(done.Asked, done.Cancelled);
    }

    private async ValueTask<OwnerStep> ReconcileOwnerAsync(ReconcileOwner owner, CancellationToken cancellationToken)
    {
        var marked = MarkTies(owner.Targets);
        IReadOnlyList<string> customers = [.. new[] { owner.CustomerId }.Concat(owner.CheckoutCustomers).OfType<string>().Distinct(StringComparer.Ordinal)];
        var asked = await AskAsync(customers, owner.Targets, cancellationToken);
        var answers = asked switch
        {
            AskAnswered answered => answered.Answers,
            AskRefused refused => refused.Answers,
            AskHalted halted => UnmarkTies(marked, halted.Answers),
        };
        var recorded = answers.Count == 0
            ? new ReconcileRecorded(0, [])
            : await billingStore.RecordReconcileAnswersAsync(owner.UserId, answers, cancellationToken);
        return recorded switch
        {
            BillingStorageError s => new OwnerStorageFailed(AskedOf(asked), s.Message),
            ReconcileRecorded done => asked switch
            {
                AskAnswered answered => new OwnerAnswered(answered.Asked, Written(done, owner.UserId)),
                AskRefused refused => new OwnerRefused(refused.Asked, Written(done, owner.UserId), refused.Reason, marked),
                AskHalted halted => new OwnerHalted(halted.Asked, Written(done, owner.UserId), halted.Reason),
            },
        };
    }

    private static int AskedOf(AskOutcome asked) =>
        asked switch
        {
            AskAnswered answered => answered.Asked,
            AskRefused refused => refused.Asked,
            AskHalted halted => halted.Asked,
        };

    private List<string> MarkTies(IReadOnlyList<ReconcileTarget> targets)
    {
        var now = timeProvider.GetUtcNow();
        var marked = new List<string>();
        foreach (var target in targets)
        {
            var tieAt = target.Cadence switch
            {
                AskAtOnce atOnce => (long?)atOnce.TieAt,
                AskHourly => null,
                AskDaily => null,
            };
            if (tieAt is { } tie)
            {
                _tiesAsked[target.SubscriptionId] = new AskedTie(tie, now);
                marked.Add(target.SubscriptionId);
            }
        }

        return marked;
    }

    private IReadOnlyList<StripeSubscriptionAnswer> UnmarkTies(IReadOnlyList<string> subscriptionIds, IReadOnlyList<StripeSubscriptionAnswer> answers)
    {
        UnmarkTies(subscriptionIds);
        return answers;
    }

    private void UnmarkTies(IReadOnlyList<string> subscriptionIds)
    {
        foreach (var subscriptionId in subscriptionIds)
        {
            _tiesAsked.Remove(subscriptionId);
        }
    }

    private int Written(ReconcileRecorded done, string userId)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var skipped in done.Unattributed.Where(skipped => _unattributedLogged.TryAdd(skipped.SubscriptionId, now)))
        {
            LogUnattributed(logger, skipped.SubscriptionId, skipped.CustomerId ?? "none", userId);
        }

        return done.Written;
    }

    private async ValueTask<AskOutcome> AskAsync(IReadOnlyList<string> customers, IReadOnlyList<ReconcileTarget> targets, CancellationToken cancellationToken)
    {
        var answers = new List<StripeSubscriptionAnswer>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var asked = 0;
        foreach (var customer in customers)
        {
            asked++;
            var listed = await stripe.ListCustomerSubscriptionsAsync(customer, PaceAsync, cancellationToken);
            AskOutcome? stop = listed switch
            {
                StripeSubscriptionsListed page => Collect(page, customer, answers, seen),
                StripeOwnerFailure refused => new AskRefused(asked, answers, refused.Reason),
                StripeNotConfigured nc => new AskHalted(asked, answers, nc.Message),
                StripeApiFailure f => new AskHalted(asked, answers, f.Message),
            };
            if (stop is { } stopped)
            {
                return stopped;
            }
        }

        return await RetrieveRestAsync(customers.Count > 0 ? customers[0] : null, targets, answers, seen, asked, cancellationToken);
    }

    private AskOutcome? Collect(StripeSubscriptionsListed page, string customerId, List<StripeSubscriptionAnswer> answers, HashSet<string> seen)
    {
        foreach (var subscriptionId in page.Unrecognized.Where(seen.Add))
        {
            SkipUnrecognized(subscriptionId, customerId);
        }

        answers.AddRange(page.Items.Where(answer => seen.Add(answer.SubscriptionId)));
        return null;
    }

    private async ValueTask<AskOutcome> RetrieveRestAsync(
        string? customerId,
        IReadOnlyList<ReconcileTarget> targets,
        List<StripeSubscriptionAnswer> answers,
        HashSet<string> seen,
        int asked,
        CancellationToken cancellationToken)
    {
        foreach (var target in targets.Where(target => !seen.Contains(target.SubscriptionId)))
        {
            asked++;
            await PaceAsync(cancellationToken);
            var fetched = await stripe.GetSubscriptionAsync(target.SubscriptionId, target.CustomerId ?? customerId, cancellationToken);
            AskOutcome? stop = fetched switch
            {
                StripeSubscriptionAnswer answer => Keep(answers, answer),
                StripeSubscriptionUnrecognized => SkipUnrecognized(target.SubscriptionId, target.CustomerId ?? customerId),
                StripeSubscriptionMissing missing => CountMissing(missing),
                StripeOwnerFailure refused => new AskRefused(asked, answers, refused.Reason),
                StripeNotConfigured nc => new AskHalted(asked, answers, nc.Message),
                StripeApiFailure f => new AskHalted(asked, answers, f.Message),
            };
            if (stop is { } stopped)
            {
                return stopped;
            }
        }

        return new AskAnswered(asked, answers);
    }

    private static AskOutcome? Keep(List<StripeSubscriptionAnswer> answers, StripeSubscriptionAnswer answer)
    {
        answers.Add(answer);
        return null;
    }

    private AskOutcome? SkipUnrecognized(string subscriptionId, string? customerId)
    {
        if (_unrecognizedLogged.TryAdd(subscriptionId, timeProvider.GetUtcNow()))
        {
            LogUnrecognized(logger, subscriptionId, customerId ?? "none");
        }

        return null;
    }

    private AskOutcome? CountMissing(StripeSubscriptionMissing missing)
    {
        if (missing.CustomerVisible)
        {
            _confirmedMissing++;
        }
        else
        {
            _unverifiedMissing++;
        }

        return null;
    }

    private async ValueTask PaceAsync(CancellationToken cancellationToken)
    {
        var wait = AskSpacing - timeProvider.GetElapsedTime(_lastAsk);
        if (_lastAsk != 0 && wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, timeProvider, cancellationToken);
        }

        _lastAsk = timeProvider.GetTimestamp();
    }

    [LoggerMessage(EventId = 7638, Level = LogLevel.Error, Message = "Stripe shows subscription {SubscriptionId} of customer {CustomerId} with a status this release does not know; nothing is stored for it, the account keeps its current state and the other subscriptions of the customer are reconciled")]
    private static partial void LogUnrecognized(ILogger logger, string subscriptionId, string customerId);

    [LoggerMessage(EventId = 7691, Level = LogLevel.Error, Message = "Stripe subscription {SubscriptionId} on customer {CustomerId} carries no userId metadata and that customer is carried by account {UserId} and at least one other account, so the subscription is stored for none of them. Set the userId metadata of the subscription in Stripe to the account it belongs to")]
    private static partial void LogUnattributed(ILogger logger, string subscriptionId, string customerId, string userId);

    [LoggerMessage(EventId = 7682, Level = LogLevel.Error, Message = "Stripe reconciliation of account {UserId} failed unexpectedly; the pass went on with the next account")]
    private static partial void LogOwnerCrashed(ILogger logger, string userId, Exception exception);
}
