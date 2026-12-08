namespace TerraScale.Server.Infrastructure;

public readonly record struct FailureLocked(DateTimeOffset RetryAt);

public readonly record struct FailureTurnBusy(TimeSpan RetryAfter);

public readonly union FailureTurnOutcome(FailureTurn, FailureLocked, FailureTurnBusy, SystemStorageError);

public readonly union FailureResetOutcome(FailureState, FailureTurnBusy, SystemStorageError);

public sealed class FailureTurn : IAsyncDisposable
{
    private readonly AuthFailures _owner;
    private readonly AuthFailures.AccountGate _gate;
    private int _left;

    internal FailureTurn(AuthFailures owner, AuthFailures.AccountGate gate, string userId, FailureScope scope, FailureState state)
    {
        _owner = owner;
        _gate = gate;
        UserId = userId;
        Scope = scope;
        State = state;
    }

    public string UserId { get; }

    public FailureScope Scope { get; }

    public FailureState State { get; }

    public ValueTask<FailureStateOutcome> RecordFailureAsync(CancellationToken cancellationToken) =>
        _owner.RecordInTurnAsync(UserId, Scope, cancellationToken);

    public ValueTask<FailureStateOutcome> RecordGuessAsync(string email, CancellationToken cancellationToken) =>
        _owner.RecordGuessInTurnAsync(UserId, email, cancellationToken);

    public ValueTask<SystemStorageError?> RecordSuccessAsync(CancellationToken cancellationToken) =>
        RecordSuccessAsync(prove: false, cancellationToken);

    public async ValueTask<SystemStorageError?> RecordSuccessAsync(bool prove, CancellationToken cancellationToken) =>
        State.Active == 0 && !prove ? null : await _owner.ClearInTurnAsync(UserId, Scope, cancellationToken);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _left, 1) == 0)
        {
            _owner.Leave(_gate, UserId, entered: true);
        }

        return ValueTask.CompletedTask;
    }
}

public sealed partial class AuthFailures
{
    public static readonly TimeSpan TurnWait = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan TurnBusyRetryAfter = TimeSpan.FromSeconds(1);

    private readonly Lock _gatesLock = new();

    private readonly Dictionary<string, AccountGate> _gates = new(StringComparer.Ordinal);

    internal sealed class AccountGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int Holders { get; set; }
    }

    public ValueTask<FailureTurnOutcome> EnterAsync(string userId, FailureScope scope, CancellationToken cancellationToken) =>
        EnterCoreAsync(userId, scope, null, cancellationToken);

    private async ValueTask<FailureTurnOutcome> EnterCoreAsync(string userId, FailureScope scope, string? email, CancellationToken cancellationToken)
    {
        var before = await CheckAsync(userId, scope, cancellationToken);
        switch (before)
        {
            case SystemStorageError failure:
                return failure;
            case FailureState state when Later(state.RetryAt, GuessLockedUntil(email)) is { } retryAt:
                return new FailureLocked(retryAt);
        }

        var gate = Join(userId);
        if (!await WaitAsync(gate, userId, cancellationToken))
        {
            return new FailureTurnBusy(TurnBusyRetryAfter);
        }

        var handedOver = false;
        try
        {
            var inside = await CheckAsync(userId, scope, cancellationToken);
            FailureTurnOutcome outcome = inside switch
            {
                FailureState state when Later(state.RetryAt, GuessLockedUntil(email)) is { } retryAt => new FailureLocked(retryAt),
                FailureState open => new FailureTurn(this, gate, userId, scope, open),
                SystemStorageError failure => failure,
            };
            handedOver = outcome is FailureTurn;
            return outcome;
        }
        finally
        {
            if (!handedOver)
            {
                Leave(gate, userId, entered: true);
            }
        }
    }

    private static DateTimeOffset? Later(DateTimeOffset? first, DateTimeOffset? second) =>
        first is { } a && second is { } b ? (a >= b ? a : b) : first ?? second;

    public async ValueTask<FailureResetOutcome> ResetAsync(string userId, FailureScope scope, CancellationToken cancellationToken)
    {
        var gate = Join(userId);
        if (!await WaitAsync(gate, userId, cancellationToken))
        {
            return new FailureTurnBusy(TurnBusyRetryAfter);
        }

        try
        {
            var state = await CheckAsync(userId, scope, cancellationToken);
            return state switch
            {
                FailureState { Active: 0 } clean => clean,
                FailureState => await ClearedStateAsync(userId, scope, cancellationToken),
                SystemStorageError failure => failure,
            };
        }
        finally
        {
            Leave(gate, userId, entered: true);
        }
    }

    private async ValueTask<FailureResetOutcome> ClearedStateAsync(string userId, FailureScope scope, CancellationToken cancellationToken)
    {
        if (await ClearInTurnAsync(userId, scope, cancellationToken) is { } failure)
        {
            return failure;
        }

        return new FailureState(0, null);
    }

    internal void Leave(AccountGate gate, string userId, bool entered)
    {
        if (entered)
        {
            gate.Semaphore.Release();
        }

        lock (_gatesLock)
        {
            gate.Holders--;
            if (gate.Holders == 0)
            {
                _gates.Remove(userId);
                gate.Semaphore.Dispose();
            }
        }
    }

    private AccountGate Join(string userId)
    {
        lock (_gatesLock)
        {
            if (!_gates.TryGetValue(userId, out var gate))
            {
                gate = new AccountGate();
                _gates[userId] = gate;
            }

            gate.Holders++;
            return gate;
        }
    }

    private async ValueTask<bool> WaitAsync(AccountGate gate, string userId, CancellationToken cancellationToken)
    {
        var entered = false;
        try
        {
            entered = await gate.Semaphore.WaitAsync(TurnWait, cancellationToken);
            return entered;
        }
        finally
        {
            if (!entered)
            {
                Leave(gate, userId, entered: false);
            }
        }
    }
}
