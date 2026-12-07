namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class MailTransportRouter : IMailTransport
{
    public const int CircuitFailureThreshold = 5;
    public static readonly TimeSpan CircuitOpenDuration = TimeSpan.FromSeconds(60);

    private const string DisabledReason =
        "Email delivery is not configured. Set TS_CF_ACCOUNT_ID+TS_CF_API_TOKEN, TS_SMTP_HOST, or TS_SMTP_CAPTURE_DIR.";

    private readonly IMailTransport[] _providers;
    private readonly ProviderState[] _states;
    private readonly MailConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MailTransportRouter> _logger;
    private readonly Lock _gate = new();
    private int _cursor = -1;

    public MailTransportRouter(
        IReadOnlyList<IMailTransport> providers,
        MailConfig config,
        TimeProvider timeProvider,
        ILogger<MailTransportRouter> logger)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _providers = [.. providers];
        _states = new ProviderState[_providers.Length];
        for (var i = 0; i < _states.Length; i++)
        {
            _states[i] = new ProviderState();
        }

        _config = config;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public string Name => _providers.Length switch
    {
        0 => "disabled",
        1 => _providers[0].Name,
        _ => $"router({StrategyName})",
    };

    public string StrategyName => _config.Strategy == MailRoutingStrategy.RoundRobin ? "round_robin" : "failover";

    public bool IsConfigured => _providers.Length > 0;

    public IReadOnlyList<MailProviderHealth> GetProviderHealth()
    {
        var now = _timeProvider.GetUtcNow();
        var health = new MailProviderHealth[_providers.Length];
        lock (_gate)
        {
            for (var i = 0; i < _providers.Length; i++)
            {
                var state = _states[i];
                var open = state.CircuitOpenUntil is { } until && now < until;
                health[i] = new MailProviderHealth(
                    _providers[i].Name,
                    open,
                    open ? state.CircuitOpenUntil : null,
                    state.Delivered,
                    state.Failed);
            }
        }

        return health;
    }

    public async ValueTask<MailSendOutcome> SendAsync(OutgoingMail mail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);

        if (_providers.Length == 0)
        {
            return new MailDisabled(DisabledReason);
        }

        if (_providers.Length == 1)
        {
            var outcome = await _providers[0].SendAsync(mail, cancellationToken);
            RecordSingleOutcome(0, outcome);
            return outcome;
        }

        var candidates = SelectCandidates();
        List<string>? failureReasons = null;
        TimeSpan? minRetryAfter = null;
        string? lastDisabledReason = null;

        for (var attempt = 0; attempt < candidates.Count; attempt++)
        {
            var providerIndex = candidates[attempt];
            var provider = _providers[providerIndex];
            var hasNext = attempt + 1 < candidates.Count;
            var outcome = await provider.SendAsync(mail, cancellationToken);

            switch (outcome)
            {
                case MailSent sent:
                    RecordSuccess(providerIndex);
                    return sent;

                case MailRejected rejected:
                    if (!rejected.ProviderSide)
                    {
                        return rejected;
                    }

                    RecordProviderRejection(providerIndex);
                    LogCircuitOpened(_logger, provider.Name, (int)CircuitOpenDuration.TotalSeconds, rejected.Reason);
                    if (hasNext)
                    {
                        LogFailover(_logger, provider.Name, _providers[candidates[attempt + 1]].Name, rejected.Reason);
                    }

                    failureReasons ??= new List<string>(candidates.Count);
                    failureReasons.Add($"{provider.Name}: {rejected.Reason}");
                    break;

                case MailTransientFailure transient:
                    var opened = RecordTransientFailure(providerIndex);
                    if (opened)
                    {
                        LogCircuitOpened(_logger, provider.Name, (int)CircuitOpenDuration.TotalSeconds, transient.Reason);
                    }

                    if (hasNext)
                    {
                        LogFailover(_logger, provider.Name, _providers[candidates[attempt + 1]].Name, transient.Reason);
                    }

                    failureReasons ??= new List<string>(candidates.Count);
                    failureReasons.Add($"{provider.Name}: {transient.Reason}");
                    if (transient.RetryAfter is { } retryAfter && (minRetryAfter is null || retryAfter < minRetryAfter.Value))
                    {
                        minRetryAfter = retryAfter;
                    }

                    break;

                case MailDisabled disabled:
                    lastDisabledReason = disabled.Reason;
                    break;
            }
        }

        if (failureReasons is { Count: > 0 })
        {
            return new MailTransientFailure(string.Join("; ", failureReasons), minRetryAfter);
        }

        return new MailDisabled(lastDisabledReason ?? DisabledReason);
    }

    private List<int> SelectCandidates()
    {
        var startIndex = _config.Strategy == MailRoutingStrategy.RoundRobin
            ? (int)((uint)Interlocked.Increment(ref _cursor) % (uint)_providers.Length)
            : 0;

        var now = _timeProvider.GetUtcNow();
        var healthy = new List<int>(_providers.Length);
        var earliestTrippedIndex = -1;
        var earliestTrippedUntil = DateTimeOffset.MaxValue;

        lock (_gate)
        {
            for (var offset = 0; offset < _providers.Length; offset++)
            {
                var index = (startIndex + offset) % _providers.Length;
                var openUntil = _states[index].CircuitOpenUntil;
                if (openUntil is null || now >= openUntil.Value)
                {
                    healthy.Add(index);
                }
                else if (earliestTrippedIndex < 0 || openUntil.Value < earliestTrippedUntil)
                {
                    earliestTrippedIndex = index;
                    earliestTrippedUntil = openUntil.Value;
                }
            }
        }

        if (healthy.Count > 0)
        {
            return healthy;
        }

        return [earliestTrippedIndex];
    }

    private void RecordSingleOutcome(int index, MailSendOutcome outcome)
    {
        switch (outcome)
        {
            case MailSent:
                RecordSuccess(index);
                break;

            case MailRejected rejected:
                if (rejected.ProviderSide)
                {
                    RecordProviderRejection(index);
                }

                break;

            case MailTransientFailure:
                RecordTransientFailure(index);
                break;

            case MailDisabled:
                break;
        }
    }

    private void RecordSuccess(int index)
    {
        lock (_gate)
        {
            var state = _states[index];
            state.Delivered++;
            state.ConsecutiveFailures = 0;
            state.CircuitOpenUntil = null;
        }
    }

    private void RecordProviderRejection(int index)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            var state = _states[index];
            state.Failed++;
            if (state.ConsecutiveFailures < CircuitFailureThreshold)
            {
                state.ConsecutiveFailures = CircuitFailureThreshold;
            }

            state.CircuitOpenUntil = now + CircuitOpenDuration;
        }
    }

    private bool RecordTransientFailure(int index)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            var state = _states[index];
            state.Failed++;
            state.ConsecutiveFailures++;
            if (state.ConsecutiveFailures >= CircuitFailureThreshold)
            {
                state.CircuitOpenUntil = now + CircuitOpenDuration;
                return true;
            }

            return false;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Mail delivery failed on provider {Provider}; failing over to {NextProvider}: {Reason}")]
    private static partial void LogFailover(ILogger logger, string provider, string nextProvider, string reason);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Mail provider {Provider} circuit opened for {DurationSeconds}s: {Reason}")]
    private static partial void LogCircuitOpened(ILogger logger, string provider, int durationSeconds, string reason);

    private sealed class ProviderState
    {
        public int ConsecutiveFailures { get; set; }

        public DateTimeOffset? CircuitOpenUntil { get; set; }

        public long Delivered { get; set; }

        public long Failed { get; set; }
    }
}
