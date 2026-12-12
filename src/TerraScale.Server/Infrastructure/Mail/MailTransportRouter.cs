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

        var candidates = SelectCandidates();
        List<string>? failureReasons = null;
        TimeSpan? minRetryAfter = null;
        string? lastDisabledReason = null;

        for (var attempt = 0; attempt < candidates.Count; attempt++)
        {
            if (mail.ExpiresAt is { } expiresAt && expiresAt <= _timeProvider.GetUtcNow())
            {
                return new MailRejected("Email expired before delivery.");
            }

            var providerIndex = candidates[attempt];
            var provider = _providers[providerIndex];
            var hasNext = attempt + 1 < candidates.Count;
            var outcome = await provider.SendAsync(mail, cancellationToken);

            MailSendOutcome? terminal = outcome switch
            {
                MailSent sent => RecordSuccess(providerIndex, sent),
                MailRejected rejected when !rejected.ProviderSide => rejected,
                MailRejected rejected => FailOver(rejected.Reason, RecordProviderRejection(providerIndex)),
                MailTransientFailure transient => FailOver(transient.Reason, RecordTransientFailure(providerIndex), transient.RetryAfter),
                MailAcceptanceUnconfirmed uncertain => RecordUnconfirmed(uncertain),
                MailDisabled disabled => SkipDisabled(disabled),
            };
            if (terminal is { } result)
            {
                return result;
            }

            MailSendOutcome? SkipDisabled(MailDisabled disabled)
            {
                lastDisabledReason = disabled.Reason;
                return null;
            }

            MailSendOutcome RecordUnconfirmed(MailAcceptanceUnconfirmed uncertain)
            {
                if (RecordTransientFailure(providerIndex))
                {
                    LogCircuitOpened(_logger, provider.Name, (int)CircuitOpenDuration.TotalSeconds, uncertain.Reason);
                }

                return uncertain;
            }

            MailSendOutcome? FailOver(string reason, bool opened, TimeSpan? retryAfter = null)
            {
                if (opened)
                {
                    LogCircuitOpened(_logger, provider.Name, (int)CircuitOpenDuration.TotalSeconds, reason);
                }

                if (hasNext)
                {
                    LogFailover(_logger, provider.Name, _providers[candidates[attempt + 1]].Name, reason);
                }

                failureReasons ??= new List<string>(candidates.Count);
                failureReasons.Add($"{provider.Name}: {reason}");
                if (retryAfter is { } delay && (minRetryAfter is null || delay < minRetryAfter.Value))
                {
                    minRetryAfter = delay;
                }

                return null;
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

    private MailSendOutcome RecordSuccess(int index, MailSent sent)
    {
        lock (_gate)
        {
            var state = _states[index];
            state.Delivered++;
            state.ConsecutiveFailures = 0;
            state.CircuitOpenUntil = null;
            return sent;
        }
    }

    private bool RecordProviderRejection(int index)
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
            return true;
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
