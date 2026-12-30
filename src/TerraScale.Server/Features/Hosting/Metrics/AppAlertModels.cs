namespace TerraScale.Server.Features.Hosting.Metrics;

internal static class AppAlertKinds
{
    public const string ErrorRate = "error_rate";
    public const string P95Duration = "p95_duration";
    public const string DeadLetter = "dead_letter";
}

internal static class AppAlertStatuses
{
    public const string Normal = "normal";
    public const string Pending = "pending";
    public const string Firing = "firing";
}

internal static class AppAlertPublicStates
{
    public const string Ok = "ok";
    public const string Firing = "firing";
    public const string Recovering = "recovering";
    public const string Unknown = "unknown";
}

internal sealed record AppAlertKindState(
    string Kind,
    string State,
    DateTimeOffset? Since,
    DateTimeOffset? LastStartedAt,
    DateTimeOffset? LastRecoveredAt,
    double? TriggeredValue,
    double? LastValue,
    double? LastLimit,
    DateTimeOffset? UpdatedAt);

internal sealed record AppAlertRule(
    string ProjectId,
    string App,
    bool Enabled = false,
    double ErrorRateLimit = 0.05,
    long MinRequests = 20,
    double P95DurationMsLimit = 2000.0,
    int SustainedMinutes = 5,
    int RecoveryMinutes = 2,
    bool DeadLetterEnabled = false,
    bool EmailEnabled = true,
    bool WebhookEnabled = true,
    bool Configured = false,
    DateTimeOffset? UpdatedAt = null,
    string? UpdatedBy = null)
{
    public const double DefaultErrorRateLimit = 0.05;
    public const long DefaultMinRequests = 20;
    public const double DefaultP95DurationMsLimit = 2000.0;
    public const int DefaultSustainedMinutes = 5;
    public const int DefaultRecoveryMinutes = 2;
    public const double MaxP95DurationMsLimit = 600_000.0;
    public const long MaxMinRequests = 1_000_000;
    public const int MaxMinutes = 60;

    public static AppAlertRule Default(string projectId, string app) => new(projectId, app);

    public AppAlertRuleResponse ToResponse() => new(
        ProjectId,
        App,
        Enabled,
        ErrorRateLimit,
        P95DurationMsLimit,
        MinRequests,
        SustainedMinutes,
        RecoveryMinutes,
        DeadLetterEnabled,
        EmailEnabled,
        WebhookEnabled,
        Configured,
        UpdatedAt,
        UpdatedBy);
}

internal sealed record PutAppAlertRuleRequest(
    bool Enabled,
    double ErrorRateLimit,
    double P95DurationMsLimit,
    long MinRequests,
    int SustainedMinutes,
    int RecoveryMinutes,
    bool DeadLetterEnabled,
    bool EmailEnabled,
    bool WebhookEnabled)
{
    public string? Validate()
    {
        if (!double.IsFinite(ErrorRateLimit) || ErrorRateLimit <= 0 || ErrorRateLimit > 1.0)
        {
            return "errorRateLimit must be a finite number greater than 0 and at most 1.0.";
        }

        if (!double.IsFinite(P95DurationMsLimit) || P95DurationMsLimit <= 0 || P95DurationMsLimit > AppAlertRule.MaxP95DurationMsLimit)
        {
            return $"p95DurationMsLimit must be a finite number greater than 0 and at most {AppAlertRule.MaxP95DurationMsLimit:0}.";
        }

        if (MinRequests < 1 || MinRequests > AppAlertRule.MaxMinRequests)
        {
            return $"minRequests must be between 1 and {AppAlertRule.MaxMinRequests}.";
        }

        if (SustainedMinutes < 1 || SustainedMinutes > AppAlertRule.MaxMinutes)
        {
            return $"sustainedMinutes must be between 1 and {AppAlertRule.MaxMinutes}.";
        }

        if (RecoveryMinutes < 1 || RecoveryMinutes > AppAlertRule.MaxMinutes)
        {
            return $"recoveryMinutes must be between 1 and {AppAlertRule.MaxMinutes}.";
        }

        return null;
    }
}

internal sealed record AppAlertRuleResponse(
    string ProjectId,
    string App,
    bool Enabled,
    double ErrorRateLimit,
    double P95DurationMsLimit,
    long MinRequests,
    int SustainedMinutes,
    int RecoveryMinutes,
    bool DeadLetterEnabled,
    bool EmailEnabled,
    bool WebhookEnabled,
    bool Configured,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    IReadOnlyList<AppAlertKindState>? States = null);

internal readonly record struct AppAlertRuleSaved;
internal readonly union AppAlertRuleLoadResult(AppAlertRule, AppMetricsStorageFailure);
internal readonly union AppAlertRuleSaveResult(AppAlertRule, AppMetricsStorageFailure);

internal readonly record struct AppAlertPeerNode(string Node, bool Reachable);

internal sealed record AppAlertState(
    string ProjectId,
    string App,
    string Kind,
    string Status,
    long Episode,
    long? BreachedSinceEpoch,
    long? HealthySinceEpoch,
    long LastSeenDeadLetters,
    double LastValue,
    double LastLimit,
    long UpdatedAtEpoch,
    long? LastStartedAtEpoch = null,
    long? LastRecoveredAtEpoch = null,
    double? TriggeredValue = null)
{
    public static AppAlertState Initial(string projectId, string app, string kind, long nowEpoch) =>
        new(projectId, app, kind, AppAlertStatuses.Normal, 0, null, null, 0, 0, 0, nowEpoch);

    public AppAlertKindState ToKindState()
    {
        var state = Status switch
        {
            AppAlertStatuses.Firing when HealthySinceEpoch is not null => AppAlertPublicStates.Recovering,
            AppAlertStatuses.Firing => AppAlertPublicStates.Firing,
            _ => AppAlertPublicStates.Ok,
        };
        var sinceEpoch = state switch
        {
            AppAlertPublicStates.Firing => BreachedSinceEpoch ?? LastStartedAtEpoch ?? UpdatedAtEpoch,
            AppAlertPublicStates.Recovering => HealthySinceEpoch ?? UpdatedAtEpoch,
            _ => LastRecoveredAtEpoch ?? UpdatedAtEpoch,
        };
        return new AppAlertKindState(
            Kind,
            state,
            DateTimeOffset.FromUnixTimeSeconds(sinceEpoch),
            LastStartedAtEpoch is { } started ? DateTimeOffset.FromUnixTimeSeconds(started) : null,
            LastRecoveredAtEpoch is { } recovered ? DateTimeOffset.FromUnixTimeSeconds(recovered) : null,
            TriggeredValue,
            LastValue,
            LastLimit,
            DateTimeOffset.FromUnixTimeSeconds(UpdatedAtEpoch));
    }
}

internal enum AppAlertTransition
{
    Started,
    Recovered,
}

internal sealed record AppAlertEvent(
    string ProjectId,
    string App,
    string Kind,
    AppAlertTransition Transition,
    long Episode,
    double Value,
    double Limit,
    int WindowMinutes,
    DateTimeOffset OccurredAt,
    string Summary,
    bool EmailEnabled = true,
    bool WebhookEnabled = true);

internal sealed record AppAlertEventData(
    string App,
    string Kind,
    string State,
    long Episode,
    double Value,
    double Limit,
    int WindowMinutes,
    string Summary);
