using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct PlatformFeatureEnabled;
public readonly record struct PlatformFeatureDisabled;
public readonly union PlatformFeatureOutcome(PlatformFeatureEnabled, PlatformFeatureDisabled, SystemStorageError);

public static class PlatformFeatures
{
    public const string Apps = "apps";
    public const string Containers = "containers";
    public const string Registry = "registry";
    public const string Functions = "functions";

    public static bool Restricted(string key) => key is Apps or Containers or Registry or Functions;

    public const string Signups = "signups";
    public const string Checkout = "checkout";
    public const string Projects = "create-projects";
    public const string Databases = "create-databases";
    public const string Webhooks = "create-webhooks";

    public static async ValueTask<PlatformFeatureOutcome> CheckAsync(
        FeatureGateStore features, string key, string? ownerId, CancellationToken cancellationToken)
    {
        if (ownerId is { Length: > 0 } && !string.Equals(key, Signups, StringComparison.Ordinal)
            && await features.IsPlatformOwnerAsync(ownerId, cancellationToken))
        {
            return new PlatformFeatureEnabled();
        }

        var result = await features.EvaluateAsync(PlatformIdentity.ProjectId, key, ownerId, cancellationToken);
        return result switch
        {
            FeatureDecision { Enabled: true } => new PlatformFeatureEnabled(),
            FeatureDecision => new PlatformFeatureDisabled(),
            SystemStorageError error => error,
        };
    }

    public static async ValueTask<IResult> RunAsync(
        FeatureGateStore features, string key, string? ownerId, Func<ValueTask<IResult>> action, CancellationToken cancellationToken)
    {
        var result = await CheckAsync(features, key, ownerId, cancellationToken);
        return result switch
        {
            PlatformFeatureEnabled => await action(),
            PlatformFeatureDisabled => Disabled(),
            SystemStorageError => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "feature_unavailable", "Feature availability could not be checked."),
        };
    }

    public static IResult Disabled() =>
        RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "feature_disabled", "This feature is currently disabled.");
}
