using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Identity;

public sealed class AuthModule(FeatureGateStore features) : IAppHostModule
{
    public const string ModuleName = "ts_auth";

    private sealed record SessionUser(
        string Id,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Email);

    private sealed record SessionTenant(string Id, string ExternalId, string? Slug);

    private sealed record SessionPayload(SessionUser? User, SessionTenant? Tenant);

    private sealed record FeaturePayload(bool Enabled);

    public string Name => ModuleName;

    public ValueTask<HostCallResult> CallAsync(
        AppInvocation invocation,
        HostRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);

        return request.Op switch
        {
            "session" => ValueTask.FromResult<HostCallResult>(Session(invocation)),
            "feature" => FeatureAsync(invocation, request.Meta, cancellationToken),
            _ => ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Unsupported ts_auth operation.")),
        };
    }

    private static HostAnswer Session(AppInvocation invocation)
    {
        var user = invocation.User is { } caller
            ? new SessionUser(caller.Id, caller.Email)
            : null;
        var tenant = invocation.Tenant is { } current
            ? new SessionTenant(current.Id, current.ExternalId, current.Slug)
            : null;
        return new HostAnswer(JsonSerializer.SerializeToElement(new SessionPayload(user, tenant), SessionJsonOptions));
    }

    private async ValueTask<HostCallResult> FeatureAsync(
        AppInvocation invocation,
        JsonElement meta,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(invocation.Key.ProjectId))
        {
            return HostFailure.Forbidden("Feature flags are not available for platform projects.");
        }

        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("key", out var keyElement)
            || keyElement.ValueKind != JsonValueKind.String
            || keyElement.GetString() is not { } key)
        {
            return HostFailure.Invalid("key is required.");
        }

        var tenantId = invocation.Tenant?.Id;
        if (FeatureGateStore.Validate(invocation.Key.ProjectId, key, tenantId) is { } invalid)
        {
            return HostFailure.Invalid(invalid.Message);
        }

        try
        {
            var outcome = await features.EvaluateAsync(
                invocation.Key.ProjectId,
                key,
                tenantId,
                cancellationToken).ConfigureAwait(false);
            return outcome switch
            {
                FeatureDecision decision => new HostAnswer(
                    JsonSerializer.SerializeToElement(new FeaturePayload(decision.Enabled), ServerJson.Options)),
                SystemStorageError => HostFailure.Unavailable("Feature flags are temporarily unavailable."),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    private static readonly JsonSerializerOptions SessionJsonOptions = new(ServerJson.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}
