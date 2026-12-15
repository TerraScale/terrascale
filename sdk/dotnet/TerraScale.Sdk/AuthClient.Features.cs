namespace TerraScale.Sdk;

public sealed partial class AuthClient
{
    public FeatureGatesClient Features(string projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return new FeatureGatesClient(_transport, projectId);
    }
}

public sealed record FeatureGate(string Key, bool Enabled, IReadOnlyList<FeatureOverride> Overrides);

public sealed record FeatureOverride(string TenantId, bool Enabled);

public sealed record FeatureEvaluation(string Key, bool Enabled, string Source);

internal sealed record SetFeatureRequest(bool Enabled, string? TenantId, bool? CreateOnly = null);

public readonly record struct FeatureGateChanged;

public readonly union ListFeatureGatesOutcome(IReadOnlyList<FeatureGate>, ApiFailure) : ISdkOutcome<ListFeatureGatesOutcome>
{
    static ListFeatureGatesOutcome ISdkOutcome<ListFeatureGatesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union EvaluateFeatureOutcome(FeatureEvaluation, ApiFailure) : ISdkOutcome<EvaluateFeatureOutcome>
{
    static EvaluateFeatureOutcome ISdkOutcome<EvaluateFeatureOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ChangeFeatureGateOutcome(FeatureGateChanged, ApiFailure) : ISdkOutcome<ChangeFeatureGateOutcome>
{
    static ChangeFeatureGateOutcome ISdkOutcome<ChangeFeatureGateOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed class FeatureGatesClient
{
    private readonly SdkTransport _transport;
    private readonly string _path;

    internal FeatureGatesClient(SdkTransport transport, string projectId)
    {
        _transport = transport;
        ProjectId = projectId;
        _path = $"{ProjectsClient.ProjectPath(projectId)}/auth/features";
    }

    public string ProjectId { get; }

    public Task<ListFeatureGatesOutcome> ListAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<FeatureGate>, ListFeatureGatesOutcome>(
            _path, SdkWireJsonContext.Default.ItemsResponseFeatureGate, static body => body.Items, cancellationToken);

    public Task<EvaluateFeatureOutcome> EvaluateAsync(string key, string? tenantId = null, CancellationToken cancellationToken = default) =>
        tenantId is not null && string.IsNullOrWhiteSpace(tenantId)
            ? Task.FromResult<EvaluateFeatureOutcome>(InvalidTenant())
            : _transport.GetAsync<FeatureEvaluation, EvaluateFeatureOutcome>(
                FeaturePath(key, tenantId), SdkWireJsonContext.Default.FeatureEvaluation, static body => body, cancellationToken);

    public Task<ChangeFeatureGateOutcome> CreateDefaultAsync(string key, bool enabled, CancellationToken cancellationToken = default) =>
        SetAsync(key, new SetFeatureRequest(enabled, null, CreateOnly: true), cancellationToken);

    public Task<ChangeFeatureGateOutcome> SetDefaultAsync(string key, bool enabled, CancellationToken cancellationToken = default) =>
        SetAsync(key, new SetFeatureRequest(enabled, null), cancellationToken);

    public Task<ChangeFeatureGateOutcome> SetOverrideAsync(string key, string tenantId, bool enabled, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(tenantId)
            ? Task.FromResult<ChangeFeatureGateOutcome>(InvalidTenant())
            : SetAsync(key, new SetFeatureRequest(enabled, tenantId), cancellationToken);

    public Task<ChangeFeatureGateOutcome> RemoveOverrideAsync(string key, string tenantId, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(tenantId)
            ? Task.FromResult<ChangeFeatureGateOutcome>(InvalidTenant())
            : ChangeAsync(HttpMethod.Delete, FeaturePath(key, tenantId), null, cancellationToken);

    public Task<ChangeFeatureGateOutcome> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        ChangeAsync(HttpMethod.Delete, FeaturePath(key), null, cancellationToken);

    private Task<ChangeFeatureGateOutcome> SetAsync(string key, SetFeatureRequest request, CancellationToken cancellationToken) =>
        ChangeAsync(HttpMethod.Put, FeaturePath(key), SdkTransport.Json(request, SdkWireJsonContext.Default.SetFeatureRequest), cancellationToken);

    private Task<ChangeFeatureGateOutcome> ChangeAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken) =>
        _transport.SendRawJsonAsync<ChangeFeatureGateOutcome>(method, path, content, static (_, response) =>
            response.StatusCode == System.Net.HttpStatusCode.NoContent
                ? new FeatureGateChanged()
                : (ApiFailure)new UnexpectedResponse((int)response.StatusCode, "unexpected_status", "Expected HTTP 204 for a feature gate change.", SdkTransport.RequestIdOf(response)),
            cancellationToken);

    private string FeaturePath(string key, string? tenantId = null) =>
        SdkPath.WithQuery($"{_path}/{SdkPath.Segment(key)}", ("tenantId", tenantId));

    private static ApiFailure InvalidTenant() => new ValidationFailed(ApiErrorCodes.ValidationError, "Tenant ID cannot be empty.");
}
