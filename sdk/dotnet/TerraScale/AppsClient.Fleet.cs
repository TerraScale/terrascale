using System.Text.Json.Serialization;

namespace TerraScale;

public sealed record ProjectAppSparklinePoint(
    DateTimeOffset BucketStart,
    long Requests,
    long Errors);

public sealed record ProjectAppsMetricsPoint(
    DateTimeOffset BucketStart,
    long Requests,
    long Errors,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long BackgroundFailures);

public sealed record ProjectAppsMetricsTotals(
    int Apps,
    int ActiveApps,
    int NeedsRedeploy,
    long Requests,
    long Errors,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    long LatencySamples,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long ActiveStreams,
    long ActiveSockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters);

public sealed record ProjectAppMetricsRow(
    string App,
    string Url,
    string Version,
    DateTimeOffset LastDeploy,
    string State,
    bool NeedsRedeploy,
    int? RolloutPercent,
    long Requests,
    long Errors,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    long LatencySamples,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long ActiveStreams,
    long ActiveSockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters,
    IReadOnlyList<ProjectAppSparklinePoint> Series);

public sealed record ProjectAppsMetricsResponse(
    string ProjectId,
    string Range,
    DateTimeOffset Start,
    DateTimeOffset End,
    long StepSeconds,
    ProjectAppsMetricsTotals Totals,
    IReadOnlyList<ProjectAppsMetricsPoint> Series,
    IReadOnlyList<ProjectAppMetricsRow> Apps,
    AppMetricsCoverage Coverage);

public readonly union ProjectAppsMetricsOutcome(ProjectAppsMetricsResponse, ApiFailure) : ISdkOutcome<ProjectAppsMetricsOutcome>
{
    static ProjectAppsMetricsOutcome ISdkOutcome<ProjectAppsMetricsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed partial class AppsClient
{
    public Task<ProjectAppsMetricsOutcome> GetProjectMetricsAsync(
        string projectId,
        string range = "1h",
        CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ProjectAppsMetricsResponse, ProjectAppsMetricsOutcome>(
            SdkPath.WithQuery(
                $"{AppsPath(projectId)}/metrics",
                ("range", range)),
            SdkFleetJsonContext.Default.ProjectAppsMetricsResponse,
            static body => body,
            cancellationToken);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProjectAppSparklinePoint))]
[JsonSerializable(typeof(ProjectAppsMetricsPoint))]
[JsonSerializable(typeof(ProjectAppsMetricsTotals))]
[JsonSerializable(typeof(ProjectAppMetricsRow))]
[JsonSerializable(typeof(ProjectAppsMetricsResponse))]
[JsonSerializable(typeof(AppMetricsCoverage))]
[JsonSerializable(typeof(AppMetricsNodeCoverage))]
[JsonSerializable(typeof(AppMetricsMissingNode))]
internal sealed partial class SdkFleetJsonContext : JsonSerializerContext
{
}
