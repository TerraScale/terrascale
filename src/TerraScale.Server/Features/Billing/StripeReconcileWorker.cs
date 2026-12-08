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
    private string? _lastStart;
    private int _haltingFailures;
    private int _ownerFailures;
    private int _unverifiedMissing;
    private int _confirmedMissing;
    private int _passes;
    private int _stoppedPasses;
    private string _lastPass = "not run";
    private string _lastFailure = "none";
    private DateTimeOffset _countingSince;
    private DateTimeOffset? _lastReport;

    private readonly record struct Tally(int Owners, int Asked, int Written, int FailedOwners);

    private readonly record struct PassRunning(Tally Tally);

    private readonly record struct PassHalted(Tally Tally, string Reason);

    private readonly record struct PassStorageFailed(Tally Tally, string Reason);

    private readonly union PassOutcome(PassRunning, PassHalted, PassStorageFailed);

    private readonly record struct OwnerSkipped;

    private readonly record struct OwnerAnswered(int Asked, int Written);

    private readonly record struct OwnerRefused(int Asked, int Written, string Reason);

    private readonly record struct OwnerHalted(int Asked, int Written, string Reason);

    private readonly record struct OwnerStorageFailed(int Asked, string Reason);

    private readonly union OwnerStep(OwnerSkipped, OwnerAnswered, OwnerRefused, OwnerHalted, OwnerStorageFailed);

    private readonly record struct AskAnswered(IReadOnlyList<StripeSubscriptionAnswer> Answers);

    private readonly record struct AskRefused(IReadOnlyList<StripeSubscriptionAnswer> Answers, string Reason);

    private readonly record struct AskHalted(IReadOnlyList<StripeSubscriptionAnswer> Answers, string Reason);

    private readonly union AskOutcome(AskAnswered, AskRefused, AskHalted);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!stripe.IsConfigured)
        {
            return;
        }

        using var tracking = billingStore.TrackReconcileChanges();
        try
        {
            _countingSince = timeProvider.GetUtcNow();
            await Task.Delay(InitialDelay, timeProvider, stoppingToken);
            while (true)
            {
                await RunGuardedPassAsync(stoppingToken);
                ReportProblems();
                await Task.Delay(PassInterval, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RunGuardedPassAsync(CancellationToken stoppingToken)
    {
        var started = timeProvider.GetTimestamp();
        try
        {
            var pass = await RunPassAsync(stoppingToken);
            var elapsedMs = (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;
            Record(pass, elapsedMs);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            var reason = Unexpected(ex);
            CountHaltingFailure(reason);
            Record(new PassHalted(default, reason), (long)timeProvider.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private void Record(PassOutcome pass, long elapsedMs)
    {
        var (tally, ended, stopped) = pass switch
        {
            PassRunning running => (running.Tally, "completed", 0),
            PassHalted halted => (halted.Tally, "stopped early", 1),
            PassStorageFailed failed => (failed.Tally, StorageStopped(failed.Reason), 1),
        };
        _passes++;
        _stoppedPasses += stopped;
        _lastPass = ended;
        if (tally.Asked > 0)
        {
            LogPass(logger, tally.Owners, tally.Asked, tally.Written, tally.FailedOwners, ended, elapsedMs);
        }
    }

    private string StorageStopped(string reason)
    {
        LogPassFailed(logger, reason);
        return "stopped early on a storage failure";
    }

    private async ValueTask<PassOutcome> RunPassAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var expired in _asked.Where(entry => now - entry.Value >= AskEvery).Select(static entry => entry.Key).ToArray())
        {
            _asked.Remove(expired);
        }

        var found = await billingStore.FindReconcileOwnersAsync(cancellationToken);
        return found switch
        {
            IReadOnlyList<ReconcileOwner> owners => await ReconcileOwnersAsync(Rotate(owners), cancellationToken),
            BillingStorageError s => new PassStorageFailed(default, s.Message),
        };
    }

    private List<ReconcileOwner> Rotate(IReadOnlyList<ReconcileOwner> owners)
    {
        var start = owners.TakeWhile(owner => _lastStart is { } last && string.CompareOrdinal(owner.UserId, last) <= 0).Count();
        var rotated = owners.Skip(start).Concat(owners.Take(start)).ToList();
        _lastStart = rotated.Count > 0 ? rotated[0].UserId : null;
        return rotated;
    }

    private async ValueTask<PassOutcome> ReconcileOwnersAsync(List<ReconcileOwner> owners, CancellationToken cancellationToken)
    {
        var tally = default(Tally);
        foreach (var candidate in owners.Where(owner => owner.Targets.Any(Askable)))
        {
            var pass = Fold(tally, await GuardedOwnerStepAsync(candidate, cancellationToken));
            if (pass is PassHalted or PassStorageFailed)
            {
                return pass;
            }

            tally = pass switch
            {
                PassRunning running => running.Tally,
                PassHalted halted => halted.Tally,
                PassStorageFailed failed => failed.Tally,
            };
        }

        return new PassRunning(tally);
    }

    private async ValueTask<OwnerStep> GuardedOwnerStepAsync(ReconcileOwner candidate, CancellationToken cancellationToken)
    {
        try
        {
            var planned = await billingStore.PlanReconcileAsync(candidate.UserId, cancellationToken);
            return planned switch
            {
                ReconcileOwner owner => await ReconcileOwnerAsync(owner, cancellationToken),
                BillingNotFound => new OwnerSkipped(),
                BillingStorageError s => new OwnerStorageFailed(0, s.Message),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new OwnerRefused(0, 0, Unexpected(ex));
        }
    }

    private PassOutcome Fold(Tally tally, OwnerStep step) =>
        step switch
        {
            OwnerSkipped => new PassRunning(tally),
            OwnerAnswered answered => new PassRunning(Add(tally, answered.Asked, answered.Written, 0)),
            OwnerRefused refused => new PassRunning(Add(tally, refused.Asked, refused.Written, CountOwnerFailure(refused.Reason))),
            OwnerHalted halted => new PassHalted(Add(tally, halted.Asked, halted.Written, CountHaltingFailure(halted.Reason)), halted.Reason),
            OwnerStorageFailed failed => new PassStorageFailed(Add(tally, failed.Asked, 0, 0), failed.Reason),
        };

    private static Tally Add(Tally tally, int asked, int written, int failedOwners) =>
        new(tally.Owners + (asked > 0 ? 1 : 0), tally.Asked + asked, tally.Written + written, tally.FailedOwners + failedOwners);

    private int CountOwnerFailure(string reason)
    {
        _ownerFailures++;
        _lastFailure = reason;
        return 1;
    }

    private int CountHaltingFailure(string reason)
    {
        _haltingFailures++;
        _lastFailure = reason;
        return 1;
    }

    private static string Unexpected(Exception ex) =>
        $"unexpected {ex.GetType().FullName} while reconciling; this step stored nothing further";

    private async ValueTask<OwnerStep> ReconcileOwnerAsync(ReconcileOwner owner, CancellationToken cancellationToken)
    {
        var due = owner.Targets.Where(Askable).ToArray();
        if (due.Length == 0)
        {
            return new OwnerSkipped();
        }

        var asked = await AskAsync(owner.CustomerId, due, cancellationToken);
        var answers = asked switch
        {
            AskAnswered answered => answered.Answers,
            AskRefused refused => refused.Answers,
            AskHalted halted => Unmark(due, halted.Answers),
        };
        var recorded = answers.Count == 0
            ? new ReconcileRecorded(0)
            : await billingStore.RecordReconcileAnswersAsync(owner.UserId, answers, cancellationToken);
        return recorded switch
        {
            BillingStorageError s => new OwnerStorageFailed(due.Length, s.Message),
            ReconcileRecorded done => asked switch
            {
                AskAnswered => new OwnerAnswered(due.Length, done.Written),
                AskRefused refused => new OwnerRefused(due.Length, done.Written, refused.Reason),
                AskHalted halted => new OwnerHalted(due.Length, done.Written, halted.Reason),
            },
        };
    }

    private IReadOnlyList<StripeSubscriptionAnswer> Unmark(ReconcileTarget[] due, IReadOnlyList<StripeSubscriptionAnswer> answers)
    {
        foreach (var target in due)
        {
            _asked.Remove(target.SubscriptionId);
        }

        return answers;
    }

    private bool Askable(ReconcileTarget target) =>
        !_asked.TryGetValue(target.SubscriptionId, out var last)
        || (target.TieAt is { } tie && last.ToUnixTimeSeconds() <= tie);

    private async ValueTask<AskOutcome> AskAsync(string? customerId, ReconcileTarget[] due, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var target in due)
        {
            _asked[target.SubscriptionId] = now;
        }

        var answers = new List<StripeSubscriptionAnswer>();
        if (customerId is { } customer)
        {
            await PaceAsync(cancellationToken);
            var listed = await stripe.ListCustomerSubscriptionsAsync(customer, cancellationToken);
            var first = listed switch
            {
                StripeSubscriptionsListed page => Collect(answers, page.Items),
                StripeOwnerFailure refused => new AskRefused(answers, refused.Reason),
                StripeNotConfigured nc => new AskHalted(answers, nc.Message),
                StripeApiFailure f => new AskHalted(answers, f.Message),
            };
            if (first is AskRefused or AskHalted)
            {
                return first;
            }
        }

        foreach (var target in due.Where(target => !answers.Any(answer => answer.SubscriptionId == target.SubscriptionId)))
        {
            var fetched = await RetrieveAsync(answers, target, customerId, cancellationToken);
            if (fetched is AskRefused or AskHalted)
            {
                return fetched;
            }
        }

        return new AskAnswered(answers);
    }

    private static AskOutcome Collect(List<StripeSubscriptionAnswer> answers, IReadOnlyList<StripeSubscriptionAnswer> listed)
    {
        answers.AddRange(listed);
        return new AskAnswered(answers);
    }

    private async ValueTask<AskOutcome> RetrieveAsync(
        List<StripeSubscriptionAnswer> answers,
        ReconcileTarget target,
        string? customerId,
        CancellationToken cancellationToken)
    {
        await PaceAsync(cancellationToken);
        var fetched = await stripe.GetSubscriptionAsync(target.SubscriptionId, target.CustomerId ?? customerId, cancellationToken);
        return fetched switch
        {
            StripeSubscriptionAnswer answer => Collect(answers, [answer]),
            StripeSubscriptionMissing missing => CountMissing(missing, answers),
            StripeOwnerFailure refused => new AskRefused(answers, refused.Reason),
            StripeNotConfigured nc => new AskHalted(answers, nc.Message),
            StripeApiFailure f => new AskHalted(answers, f.Message),
        };
    }

    private AskAnswered CountMissing(StripeSubscriptionMissing missing, List<StripeSubscriptionAnswer> answers)
    {
        if (missing.CustomerVisible)
        {
            _confirmedMissing++;
        }
        else
        {
            _unverifiedMissing++;
        }

        return new AskAnswered(answers);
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
        var problems = _haltingFailures + _ownerFailures + _unverifiedMissing + _confirmedMissing + _stoppedPasses;
        if (problems == 0 || (_lastReport is { } last && now - last < ReportEvery))
        {
            return;
        }

        LogProblems(logger, _countingSince, _passes, _stoppedPasses, _lastPass, _ownerFailures, _haltingFailures, _unverifiedMissing, _confirmedMissing, _lastFailure);
        _lastReport = now;
        _countingSince = now;
        _passes = 0;
        _stoppedPasses = 0;
        _haltingFailures = 0;
        _ownerFailures = 0;
        _unverifiedMissing = 0;
        _confirmedMissing = 0;
        _lastFailure = "none";
    }

    [LoggerMessage(EventId = 7634, Level = LogLevel.Information, Message = "Stripe reconciliation asked Stripe about {Asked} subscriptions of {Owners} accounts, stored {Written} changed answers, could not reconcile {FailedOwners} accounts, and {Ended} in {ElapsedMs} ms")]
    private static partial void LogPass(ILogger logger, int owners, int asked, int written, int failedOwners, string ended, long elapsedMs);

    [LoggerMessage(EventId = 7635, Level = LogLevel.Warning, Message = "Stripe reconciliation stopped a pass on a storage failure and retries in the next pass: {Reason}")]
    private static partial void LogPassFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7636, Level = LogLevel.Error, Message = "Stripe reconciliation since {Since}: {StoppedPasses} of {Passes} passes stopped early and the last one {LastPass}; {FailedOwners} account reconciliations failed on their own (Stripe refused the request, gave an unusable answer, or the step failed unexpectedly) and the pass went on; {HaltingFailures} Stripe failures stopped a pass; {UnverifiedMissing} subscriptions Stripe called missing while their customer was not visible to the key either; {ConfirmedMissing} missing with the customer visible. Last reason: {LastFailure}. No plan changed because of these; stored entitlements stay until Stripe answers")]
    private static partial void LogProblems(ILogger logger, DateTimeOffset since, int passes, int stoppedPasses, string lastPass, int failedOwners, int haltingFailures, int unverifiedMissing, int confirmedMissing, string lastFailure);
}
