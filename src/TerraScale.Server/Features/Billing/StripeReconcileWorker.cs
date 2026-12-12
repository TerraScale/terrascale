namespace TerraScale.Server.Features.Billing;

public sealed partial class StripeReconcileWorker(
    BillingStore billingStore,
    StripeAdapter stripe,
    DeletedAccountBilling deletedAccounts,
    TimeProvider timeProvider,
    ILogger<StripeReconcileWorker> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PassInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PassBudget = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan DailyPeriod = TimeSpan.FromHours(23);
    private static readonly TimeSpan HourlyPeriod = TimeSpan.FromMinutes(50);
    private static readonly TimeSpan GoneSweepEvery = TimeSpan.FromMinutes(50);
    private static readonly TimeSpan AskSpacing = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReportEvery = TimeSpan.FromDays(1);
    private const int LeadingRefusals = 3;
    private const int AtOnce = 0;
    private const int Hourly = 1;
    private const int Daily = 2;

    private readonly Dictionary<string, PendingOwner> _pending = new(StringComparer.Ordinal);
    private readonly SortedSet<PendingOwner> _queue = new(Comparer<PendingOwner>.Create(ComparePending));
    private readonly Dictionary<string, AskedTie> _tiesAsked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _goneSwept = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _unrecognizedLogged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _unattributedLogged = new(StringComparer.Ordinal);
    private DateTimeOffset? _windowEnd;
    private DateTimeOffset? _sharedLogged;
    private bool _resumeOldest;
    private long _sequence;
    private long _lastAsk;
    private int _haltingFailures;
    private int _ownerFailures;
    private int _unverifiedMissing;
    private int _confirmedMissing;
    private int _passes;
    private int _stoppedPasses;
    private int _deferredPasses;
    private string _lastPass = "not run";
    private string _lastFailure = "none";
    private DateTimeOffset _countingSince;
    private DateTimeOffset? _lastReport;

    private sealed record PendingOwner(string UserId, int Priority, long Sequence, DateTimeOffset From, DateTimeOffset To);

    private readonly record struct AskedTie(long Tie, DateTimeOffset At);

    private readonly record struct Tally(int Owners, int Asked, int Written, int FailedOwners);

    private readonly record struct PassRunning(Tally Tally);

    private readonly record struct PassDeferred(Tally Tally);

    private readonly record struct PassHalted(Tally Tally, string Reason);

    private readonly record struct PassStorageFailed(Tally Tally, string Reason);

    private readonly union PassOutcome(PassRunning, PassDeferred, PassHalted, PassStorageFailed);

    private readonly record struct PassState(Tally Tally, IReadOnlyList<RefusedOwner>? Leading, PassOutcome? Done);

    private readonly record struct RefusedOwner(PendingOwner Owner, OwnerRefused Refusal);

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
                var started = timeProvider.GetTimestamp();
                await RunGuardedPassAsync(stoppingToken);
                ReportProblems();
                var rest = PassInterval - timeProvider.GetElapsedTime(started);
                await Task.Delay(rest > TimeSpan.Zero ? rest : TimeSpan.Zero, timeProvider, stoppingToken);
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
            var pass = await RunPassAsync(started, stoppingToken);
            Record(pass, (long)timeProvider.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            LogPassCrashed(logger, ex);
            var reason = Unexpected(ex);
            CountHaltingFailure(reason);
            Record(new PassHalted(default, reason), (long)timeProvider.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private void Record(PassOutcome pass, long elapsedMs)
    {
        var (tally, ended, stopped, deferred) = pass switch
        {
            PassRunning running => (running.Tally, "completed", 0, 0),
            PassDeferred later => (later.Tally, "reached its time budget", 0, 1),
            PassHalted halted => (halted.Tally, "stopped early", 1, 0),
            PassStorageFailed failed => (failed.Tally, StorageStopped(failed.Reason), 1, 0),
        };
        _passes++;
        _stoppedPasses += stopped;
        _deferredPasses += deferred;
        _lastPass = ended;
        if (tally.Asked > 0)
        {
            LogPass(logger, tally.Owners, tally.Asked, tally.Written, tally.FailedOwners, ended, _queue.Count, elapsedMs);
        }
    }

    private string StorageStopped(string reason)
    {
        LogPassFailed(logger, reason);
        return "stopped early on a storage failure";
    }

    private async ValueTask<PassOutcome> RunPassAsync(long started, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        ExpireMarks(now);
        var found = await billingStore.FindReconcileOwnersAsync(cancellationToken);
        return found switch
        {
            IReadOnlyList<ReconcileOwner> owners => await ScheduleThenAskAsync(owners, now, started, cancellationToken),
            BillingStorageError s => new PassStorageFailed(default, s.Message),
        };
    }

    private void ExpireMarks(DateTimeOffset now)
    {
        Expire(_unrecognizedLogged, now, ReportEvery);
        Expire(_unattributedLogged, now, ReportEvery);
        Expire(_goneSwept, now, GoneSweepEvery);
        foreach (var old in _tiesAsked.Where(entry => now - entry.Value.At >= ReportEvery).Select(static entry => entry.Key).ToArray())
        {
            _tiesAsked.Remove(old);
        }
    }

    private static void Expire(Dictionary<string, DateTimeOffset> marks, DateTimeOffset now, TimeSpan age)
    {
        foreach (var expired in marks.Where(entry => now - entry.Value >= age).Select(static entry => entry.Key).ToArray())
        {
            marks.Remove(expired);
        }
    }

    private async ValueTask<PassOutcome> ScheduleThenAskAsync(IReadOnlyList<ReconcileOwner> owners, DateTimeOffset now, long started, CancellationToken cancellationToken)
    {
        var from = _windowEnd ?? now - HourlyPeriod;
        _windowEnd = now;
        foreach (var owner in owners)
        {
            if (PriorityOf(owner, from, now) is { } priority)
            {
                Enqueue(owner.UserId, priority, from, now);
            }
        }

        LogSharedCustomers(now);
        return await DrainAsync(started, cancellationToken);
    }

    private int? PriorityOf(ReconcileOwner owner, DateTimeOffset from, DateTimeOffset to) =>
        owner.CheckoutCustomers.Count > 0 || owner.Targets.Any(TieUnasked) ? AtOnce
        : owner.Targets.Any(IsHourlyTarget) && InWindow(owner.UserId, HourlyPeriod, from, to) ? Hourly
        : owner.Targets.Any(IsDailyTarget) && InWindow(owner.UserId, DailyPeriod, from, to) ? Daily
        : null;

    private static bool IsHourlyTarget(ReconcileTarget target) => target.Cadence switch
    {
        AskHourly => true,
        AskAtOnce => true,
        AskDaily => false,
    };

    private static bool IsDailyTarget(ReconcileTarget target) => target.Cadence switch
    {
        AskDaily => true,
        AskHourly => false,
        AskAtOnce => false,
    };

    private bool TieUnasked(ReconcileTarget target) => target.Cadence switch
    {
        AskAtOnce tie => !_tiesAsked.TryGetValue(target.SubscriptionId, out var asked) || asked.Tie < tie.TieAt,
        AskHourly => false,
        AskDaily => false,
    };

    private bool InWindow(string userId, TimeSpan period, DateTimeOffset from, DateTimeOffset to)
    {
        var length = (long)period.TotalSeconds;
        if ((to - from).TotalSeconds >= length)
        {
            return true;
        }

        var phase = (long)(StableHash(billingStore.ReconcileNodeId, userId) % (ulong)length);
        return Math.Floor((to.ToUnixTimeSeconds() - phase) / (double)length) > Math.Floor((from.ToUnixTimeSeconds() - phase) / (double)length);
    }

    private static ulong StableHash(string nodeId, string userId)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in string.Concat(nodeId, "\n", userId))
        {
            hash = (hash ^ c) * 1099511628211UL;
        }

        return hash;
    }

    private void Enqueue(string userId, int priority, DateTimeOffset from, DateTimeOffset to)
    {
        if (_pending.TryGetValue(userId, out var waiting))
        {
            if (waiting.Priority <= priority)
            {
                _pending[userId] = waiting with { From = from < waiting.From ? from : waiting.From, To = to };
                _queue.Remove(waiting);
                _queue.Add(_pending[userId]);
                return;
            }

            _queue.Remove(waiting);
            from = from < waiting.From ? from : waiting.From;
        }

        var owner = new PendingOwner(userId, priority, ++_sequence, from, to);
        _pending[userId] = owner;
        _queue.Add(owner);
    }

    private void Requeue(PendingOwner owner)
    {
        _resumeOldest = true;
        var again = owner with { Sequence = ++_sequence };
        _pending[owner.UserId] = again;
        _queue.Add(again);
    }

    private static int ComparePending(PendingOwner? left, PendingOwner? right) =>
        (left, right) switch
        {
            (null, null) => 0,
            (null, _) => -1,
            (_, null) => 1,
            ({ } a, { } b) when a.Priority != b.Priority => a.Priority.CompareTo(b.Priority),
            ({ } a, { } b) => a.Sequence.CompareTo(b.Sequence),
        };

    private async ValueTask<PassOutcome> DrainAsync(long started, CancellationToken cancellationToken)
    {
        var state = new PassState(default, [], null);
        while (_queue.Min is { } first)
        {
            if (timeProvider.GetElapsedTime(started) >= PassBudget)
            {
                return new PassDeferred(state.Tally);
            }

            var next = _resumeOldest ? _pending.Values.MinBy(static owner => owner.Sequence) ?? first : first;
            _resumeOldest = false;
            _queue.Remove(next);
            _pending.Remove(next.UserId);
            state = Advance(state, next, await GuardedOwnerStepAsync(next, cancellationToken));
            if (state.Done is { } done)
            {
                return done;
            }
        }

        return new PassRunning(state.Tally);
    }

    private PassState Advance(PassState state, PendingOwner owner, OwnerStep step) =>
        step switch
        {
            OwnerSkipped => state,
            OwnerAnswered answered => new PassState(Add(state.Tally, answered.Asked, answered.Written, 0), null, null),
            OwnerRefused refused => Refused(state, owner, refused),
            OwnerHalted halted => Halted(state, owner, halted),
            OwnerStorageFailed failed => StorageFailed(state, owner, failed),
        };

    private PassState StorageFailed(PassState state, PendingOwner owner, OwnerStorageFailed failed)
    {
        Requeue(owner);
        var tally = Add(state.Tally, failed.Asked, 0, 0);
        return new PassState(tally, null, new PassStorageFailed(tally, failed.Reason));
    }

    private PassState Refused(PassState state, PendingOwner owner, OwnerRefused refused)
    {
        var tally = Add(state.Tally, refused.Asked, refused.Written, CountOwnerFailure(refused.Reason));
        IReadOnlyList<RefusedOwner>? leading = state.Leading is { } open ? [.. open, new RefusedOwner(owner, refused)] : null;
        if (leading is not { Count: LeadingRefusals } first)
        {
            return new PassState(tally, leading, null);
        }

        if (first.Any(earlier => !string.Equals(earlier.Refusal.Reason, refused.Reason, StringComparison.Ordinal)))
        {
            return new PassState(tally, null, null);
        }

        foreach (var earlier in first)
        {
            UnmarkTies(earlier.Refusal.Marked);
            Requeue(earlier.Owner);
        }

        return new PassState(tally, null, new PassHalted(tally, refused.Reason));
    }

    private PassState Halted(PassState state, PendingOwner owner, OwnerHalted halted)
    {
        Requeue(owner);
        var tally = Add(state.Tally, halted.Asked, halted.Written, CountHaltingFailure(halted.Reason));
        return new PassState(tally, null, new PassHalted(tally, halted.Reason));
    }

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

    private void LogSharedCustomers(DateTimeOffset now)
    {
        if (_sharedLogged is { } last && now - last < ReportEvery)
        {
            return;
        }

        _sharedLogged = now;
        foreach (var shared in billingStore.SharedStripeCustomers())
        {
            LogSharedCustomer(logger, shared.CustomerId, shared.UserIds.Count, string.Join(", ", shared.UserIds));
        }
    }

    private void ReportProblems()
    {
        var now = timeProvider.GetUtcNow();
        var problems = _haltingFailures + _ownerFailures + _unverifiedMissing + _confirmedMissing + _stoppedPasses + _deferredPasses;
        if (problems == 0 || (_lastReport is { } last && now - last < ReportEvery))
        {
            return;
        }

        LogProblems(logger, _countingSince, _passes, _stoppedPasses, _deferredPasses, _lastPass, _ownerFailures, _haltingFailures, _unverifiedMissing, _confirmedMissing, _lastFailure);
        _lastReport = now;
        _countingSince = now;
        _passes = 0;
        _stoppedPasses = 0;
        _deferredPasses = 0;
        _haltingFailures = 0;
        _ownerFailures = 0;
        _unverifiedMissing = 0;
        _confirmedMissing = 0;
        _lastFailure = "none";
    }

    [LoggerMessage(EventId = 7634, Level = LogLevel.Information, Message = "Stripe reconciliation asked Stripe {Asked} times for {Owners} accounts, stored {Written} changed answers, could not reconcile {FailedOwners} accounts, and {Ended}; {Pending} accounts wait for the next pass; took {ElapsedMs} ms")]
    private static partial void LogPass(ILogger logger, int owners, int asked, int written, int failedOwners, string ended, int pending, long elapsedMs);

    [LoggerMessage(EventId = 7635, Level = LogLevel.Warning, Message = "Stripe reconciliation stopped a pass on a storage failure and retries in the next pass: {Reason}")]
    private static partial void LogPassFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7680, Level = LogLevel.Warning, Message = "Stripe customer {CustomerId} is carried by {Count} accounts ({UserIds}); subscriptions on it without userId metadata are stored for none of them and nothing was changed. Give each account its own customer or set userId metadata in Stripe")]
    private static partial void LogSharedCustomer(ILogger logger, string customerId, int count, string userIds);

    [LoggerMessage(EventId = 7681, Level = LogLevel.Error, Message = "Stripe reconciliation pass failed unexpectedly; the accounts still waiting are asked in the next pass")]
    private static partial void LogPassCrashed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7636, Level = LogLevel.Error, Message = "Stripe reconciliation since {Since}: {StoppedPasses} of {Passes} passes stopped early, {DeferredPasses} reached their time budget with accounts left for the next pass, and the last one {LastPass}; {FailedOwners} account reconciliations failed on their own (Stripe refused the request, gave an unusable answer, or the step failed unexpectedly) and the pass went on; {HaltingFailures} Stripe failures stopped a pass; {UnverifiedMissing} subscriptions Stripe called missing while their customer was not visible to the key either; {ConfirmedMissing} missing with the customer visible. Last reason: {LastFailure}. No plan changed because of these; stored entitlements stay until Stripe answers")]
    private static partial void LogProblems(ILogger logger, DateTimeOffset since, int passes, int stoppedPasses, int deferredPasses, string lastPass, int failedOwners, int haltingFailures, int unverifiedMissing, int confirmedMissing, string lastFailure);
}
