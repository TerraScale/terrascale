namespace TerraScale.Server.Features.Billing;

public sealed partial class StripeReconcileWorker(
    BillingStore billingStore,
    StripeAdapter stripe,
    TimeProvider timeProvider,
    ILogger<StripeReconcileWorker> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PassInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan AskSpacing = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan AskEvery = TimeSpan.FromDays(1);
    private static readonly TimeSpan ReportEvery = TimeSpan.FromDays(1);

    private readonly Dictionary<string, DateTimeOffset> _asked = new(StringComparer.Ordinal);
    private long _lastAsk;
    private int _failures;
    private int _unverifiedMissing;
    private int _confirmedMissing;
    private string _lastFailure = string.Empty;
    private DateTimeOffset _countingSince;
    private DateTimeOffset? _lastReport;

    private readonly record struct Asked(IReadOnlyList<StripeSubscriptionAnswer> Answers, bool StripeFailed);

    private readonly record struct PassResult(int Owners, int Asked, int Written, string? StorageFailure);

    private readonly record struct OwnerStep(int Asked, int Written, bool StripeFailed, string? StorageFailure);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!stripe.IsConfigured)
        {
            return;
        }

        try
        {
            _countingSince = timeProvider.GetUtcNow();
            await Task.Delay(InitialDelay, timeProvider, stoppingToken);
            while (true)
            {
                var started = timeProvider.GetTimestamp();
                var pass = await RunPassAsync(stoppingToken);
                if (pass.StorageFailure is { } reason)
                {
                    LogPassFailed(logger, reason);
                }
                else if (pass.Asked > 0)
                {
                    var elapsedMs = (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;
                    LogPass(logger, pass.Owners, pass.Asked, pass.Written, elapsedMs);
                }

                ReportProblems();
                await Task.Delay(PassInterval, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask<PassResult> RunPassAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var expired in _asked.Where(entry => now - entry.Value >= AskEvery).Select(static entry => entry.Key).ToArray())
        {
            _asked.Remove(expired);
        }

        var found = await billingStore.FindReconcileOwnersAsync(cancellationToken);
        return found switch
        {
            IReadOnlyList<ReconcileOwner> owners => await ReconcileOwnersAsync(owners, cancellationToken),
            BillingStorageError s => new PassResult(0, 0, 0, s.Message),
        };
    }

    private async ValueTask<PassResult> ReconcileOwnersAsync(IReadOnlyList<ReconcileOwner> owners, CancellationToken cancellationToken)
    {
        var result = new PassResult(0, 0, 0, null);
        foreach (var candidate in owners)
        {
            if (!candidate.Targets.Any(Askable))
            {
                continue;
            }

            var planned = await billingStore.PlanReconcileAsync(candidate.UserId, cancellationToken);
            var step = planned switch
            {
                ReconcileOwner owner => await ReconcileOwnerAsync(owner, cancellationToken),
                BillingNotFound => new OwnerStep(0, 0, false, null),
                BillingStorageError s => new OwnerStep(0, 0, false, s.Message),
            };
            result = new PassResult(
                result.Owners + (step.Asked > 0 ? 1 : 0),
                result.Asked + step.Asked,
                result.Written + step.Written,
                step.StorageFailure);
            if (step.StorageFailure is not null || step.StripeFailed)
            {
                return result;
            }
        }

        return result;
    }

    private async ValueTask<OwnerStep> ReconcileOwnerAsync(ReconcileOwner owner, CancellationToken cancellationToken)
    {
        var due = owner.Targets.Where(Askable).ToArray();
        if (due.Length == 0)
        {
            return new OwnerStep(0, 0, false, null);
        }

        var asked = await AskAsync(owner.CustomerId, due, cancellationToken);
        if (asked.StripeFailed)
        {
            foreach (var target in due)
            {
                _asked.Remove(target.SubscriptionId);
            }
        }

        if (asked.Answers.Count == 0)
        {
            return new OwnerStep(due.Length, 0, asked.StripeFailed, null);
        }

        var recorded = await billingStore.RecordReconcileAnswersAsync(owner.UserId, asked.Answers, cancellationToken);
        return recorded switch
        {
            ReconcileRecorded done => new OwnerStep(due.Length, done.Written, asked.StripeFailed, null),
            BillingStorageError s => new OwnerStep(due.Length, 0, asked.StripeFailed, s.Message),
        };
    }

    private bool Askable(ReconcileTarget target) =>
        !_asked.TryGetValue(target.SubscriptionId, out var last)
        || (target.TieAt is { } tie && last.ToUnixTimeSeconds() < tie);

    private async ValueTask<Asked> AskAsync(string? customerId, ReconcileTarget[] due, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var target in due)
        {
            _asked[target.SubscriptionId] = now;
        }

        var answers = new List<StripeSubscriptionAnswer>();
        var remaining = due;
        if (customerId is { } customer)
        {
            await PaceAsync(cancellationToken);
            var listed = await stripe.ListCustomerSubscriptionsAsync(customer, cancellationToken);
            var failed = listed switch
            {
                StripeSubscriptionsListed page => Listed(page, answers),
                StripeNotConfigured nc => Failure(nc.Message),
                StripeApiFailure f => Failure(f.Message),
            };
            if (failed)
            {
                return new Asked(answers, true);
            }

            remaining = [.. due.Where(target => !answers.Any(answer => answer.SubscriptionId == target.SubscriptionId))];
        }

        foreach (var target in remaining)
        {
            await PaceAsync(cancellationToken);
            var fetched = await stripe.GetSubscriptionAsync(target.SubscriptionId, target.CustomerId ?? customerId, cancellationToken);
            var failed = fetched switch
            {
                StripeSubscriptionAnswer answer => Answered(answer, answers),
                StripeSubscriptionMissing missing => Missing(missing),
                StripeNotConfigured nc => Failure(nc.Message),
                StripeApiFailure f => Failure(f.Message),
            };
            if (failed)
            {
                return new Asked(answers, true);
            }
        }

        return new Asked(answers, false);
    }

    private static bool Listed(StripeSubscriptionsListed page, List<StripeSubscriptionAnswer> answers)
    {
        answers.AddRange(page.Items);
        return false;
    }

    private static bool Answered(StripeSubscriptionAnswer answer, List<StripeSubscriptionAnswer> answers)
    {
        answers.Add(answer);
        return false;
    }

    private bool Missing(StripeSubscriptionMissing missing)
    {
        if (missing.CustomerVisible)
        {
            _confirmedMissing++;
        }
        else
        {
            _unverifiedMissing++;
        }

        return false;
    }

    private bool Failure(string reason)
    {
        _failures++;
        _lastFailure = reason;
        return true;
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

    private void ReportProblems()
    {
        var now = timeProvider.GetUtcNow();
        if ((_failures == 0 && _unverifiedMissing == 0 && _confirmedMissing == 0) || (_lastReport is { } last && now - last < ReportEvery))
        {
            return;
        }

        LogProblems(logger, _failures, _unverifiedMissing, _confirmedMissing, _countingSince, _lastFailure);
        _lastReport = now;
        _countingSince = now;
        _failures = 0;
        _unverifiedMissing = 0;
        _confirmedMissing = 0;
        _lastFailure = string.Empty;
    }

    [LoggerMessage(EventId = 7634, Level = LogLevel.Information, Message = "Stripe reconciliation asked Stripe about {Asked} subscriptions of {Owners} accounts and stored {Written} changed answers in {ElapsedMs} ms")]
    private static partial void LogPass(ILogger logger, int owners, int asked, int written, long elapsedMs);

    [LoggerMessage(EventId = 7635, Level = LogLevel.Warning, Message = "Stripe reconciliation stopped a pass on a storage failure and retries in the next pass: {Reason}")]
    private static partial void LogPassFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7636, Level = LogLevel.Error, Message = "Stripe reconciliation since {Since}: {Failures} Stripe requests failed (last: {LastFailure}), {UnverifiedMissing} subscriptions Stripe called missing while their customer was not visible to the key either, {ConfirmedMissing} missing with the customer visible. No plan changed because of these; stored entitlements stay until Stripe answers")]
    private static partial void LogProblems(ILogger logger, int failures, int unverifiedMissing, int confirmedMissing, DateTimeOffset since, string lastFailure);
}
