using System.Globalization;

namespace TerraScale;

public sealed partial class FunctionsClient
{
    public Task<ListPageOutcome<FunctionInvocationSummary>> ListInvocationsAsync(
        string projectId,
        string function,
        FunctionInvocationFilter? filter = null,
        string environment = Production,
        string? cursor = null,
        int limit = 50,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<FunctionInvocationSummary>, ListPageOutcome<FunctionInvocationSummary>>(
            SdkPath.WithQuery(
                $"{FunctionPath(projectId, function)}/invocations",
                ("environment", environment),
                ("status", filter?.Status is { } status ? EnumText(status) : null),
                ("trigger", filter?.Trigger is { } trigger ? EnumText(trigger) : null),
                ("handler", filter?.Handler),
                ("version", filter?.Version?.ToString(CultureInfo.InvariantCulture)),
                ("from", filter?.From?.ToString("O", CultureInfo.InvariantCulture)),
                ("to", filter?.To?.ToString("O", CultureInfo.InvariantCulture)),
                ("cursor", cursor),
                ("limit", Limit(limit))),
            Json.ItemsResponseFunctionInvocationSummary,
            static body => body.ToPage(),
            cancellationToken);

    public Task<FunctionInvocationOutcome> GetInvocationAsync(string projectId, string function, string invocation, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<FunctionInvocationDetail, FunctionInvocationOutcome>(
            $"{FunctionPath(projectId, function)}/invocations/{SdkPath.Segment(invocation)}", Json.FunctionInvocationDetail, static body => body, cancellationToken);

    public Task<FunctionMetricsOutcome> GetMetricsAsync(
        string projectId,
        string function,
        FunctionMetricsRange range,
        string environment = Production,
        string? handler = null,
        int? version = null,
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<FunctionMetrics, FunctionMetricsOutcome>(
            SdkPath.WithQuery(
                $"{FunctionPath(projectId, function)}/metrics",
                ("range", EnumText(range)),
                ("environment", environment),
                ("handler", handler),
                ("version", version?.ToString(CultureInfo.InvariantCulture))),
            Json.FunctionMetrics,
            static body => body,
            cancellationToken);

    public Task<ListPageOutcome<FunctionIssue>> ListIssuesAsync(
        string projectId, string function, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<FunctionIssue>, ListPageOutcome<FunctionIssue>>(
            SdkPath.WithQuery($"{FunctionPath(projectId, function)}/issues", ("cursor", cursor), ("limit", Limit(limit))),
            Json.ItemsResponseFunctionIssue,
            static body => body.ToPage(),
            cancellationToken);

    public Task<ListPageOutcome<FunctionEnvironmentInfo>> ListEnvironmentsAsync(string projectId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<FunctionEnvironmentInfo>, ListPageOutcome<FunctionEnvironmentInfo>>(
            EnvironmentsPath(projectId), Json.ItemsResponseFunctionEnvironmentInfo, static body => body.ToPage(), cancellationToken);

    public Task<FunctionEnvironmentOutcome> CreateEnvironmentAsync(string projectId, CreateFunctionEnvironmentRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateFunctionEnvironmentRequest, FunctionEnvironmentInfo, FunctionEnvironmentOutcome>(
            HttpMethod.Post, EnvironmentsPath(projectId), request, Json.CreateFunctionEnvironmentRequest, Json.FunctionEnvironmentInfo, static body => body, cancellationToken);
    }

    public Task<FunctionEnvironmentOutcome> UpdateEnvironmentSettingsAsync(
        string projectId, string environment, UpdateFunctionEnvironmentSettingsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<UpdateFunctionEnvironmentSettingsRequest, FunctionEnvironmentInfo, FunctionEnvironmentOutcome>(
            HttpMethod.Patch, $"{EnvironmentsPath(projectId)}/{SdkPath.Segment(environment)}", request, Json.UpdateFunctionEnvironmentSettingsRequest, Json.FunctionEnvironmentInfo, static body => body, cancellationToken);
    }

    public Task<FunctionDeletedOutcome> DeleteEnvironmentAsync(string projectId, string environment, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<FunctionDeletedName, FunctionDeletedOutcome>(
            $"{EnvironmentsPath(projectId)}/{SdkPath.Segment(environment)}", Json.FunctionDeletedName, static body => body, cancellationToken);

    public Task<ListPageOutcome<FunctionSecret>> ListSecretsAsync(string projectId, string environment = Production, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<FunctionSecret>, ListPageOutcome<FunctionSecret>>(
            SdkPath.WithQuery(SecretsPath(projectId), ("environment", environment)), Json.ItemsResponseFunctionSecret, static body => body.ToPage(), cancellationToken);

    public Task<FunctionSecretOutcome> PutSecretAsync(string projectId, string environment, string name, PutFunctionSecretRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<PutFunctionSecretRequest, FunctionSecret, FunctionSecretOutcome>(
            HttpMethod.Put, SecretPath(projectId, environment, name), request, Json.PutFunctionSecretRequest, Json.FunctionSecret, static body => body, cancellationToken);
    }

    public Task<FunctionDeletedOutcome> DeleteSecretAsync(string projectId, string environment, string name, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<FunctionDeletedName, FunctionDeletedOutcome>(SecretPath(projectId, environment, name), Json.FunctionDeletedName, static body => body, cancellationToken);

    private static string EnvironmentsPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/function-environments";

    private static string SecretsPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/function-secrets";

    private static string SecretPath(string projectId, string environment, string name) =>
        $"{SecretsPath(projectId)}/{SdkPath.Segment(environment)}/{SdkPath.Segment(name)}";
}
