namespace TerraScale;

public readonly union FunctionSummaryOutcome(FunctionSummary, ApiFailure) : ISdkOutcome<FunctionSummaryOutcome>
{
    static FunctionSummaryOutcome ISdkOutcome<FunctionSummaryOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionDetailOutcome(FunctionDetail, ApiFailure) : ISdkOutcome<FunctionDetailOutcome>
{
    static FunctionDetailOutcome ISdkOutcome<FunctionDetailOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionVersionOutcome(FunctionVersionDetail, ApiFailure) : ISdkOutcome<FunctionVersionOutcome>
{
    static FunctionVersionOutcome ISdkOutcome<FunctionVersionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionSourcesOutcome(FunctionSources, ApiFailure) : ISdkOutcome<FunctionSourcesOutcome>
{
    static FunctionSourcesOutcome ISdkOutcome<FunctionSourcesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionEnvironmentStateOutcome(FunctionEnvironmentState, ApiFailure) : ISdkOutcome<FunctionEnvironmentStateOutcome>
{
    static FunctionEnvironmentStateOutcome ISdkOutcome<FunctionEnvironmentStateOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionInvocationOutcome(FunctionInvocationDetail, ApiFailure) : ISdkOutcome<FunctionInvocationOutcome>
{
    static FunctionInvocationOutcome ISdkOutcome<FunctionInvocationOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionMetricsOutcome(FunctionMetrics, ApiFailure) : ISdkOutcome<FunctionMetricsOutcome>
{
    static FunctionMetricsOutcome ISdkOutcome<FunctionMetricsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionTestOutcome(FunctionTestResult, ApiFailure) : ISdkOutcome<FunctionTestOutcome>
{
    static FunctionTestOutcome ISdkOutcome<FunctionTestOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionEnvironmentOutcome(FunctionEnvironmentInfo, ApiFailure) : ISdkOutcome<FunctionEnvironmentOutcome>
{
    static FunctionEnvironmentOutcome ISdkOutcome<FunctionEnvironmentOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionSecretOutcome(FunctionSecret, ApiFailure) : ISdkOutcome<FunctionSecretOutcome>
{
    static FunctionSecretOutcome ISdkOutcome<FunctionSecretOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed record FunctionCallResult(System.Text.Json.JsonElement Value);

public readonly union FunctionCallOutcome(FunctionCallResult, ApiFailure) : ISdkOutcome<FunctionCallOutcome>
{
    static FunctionCallOutcome ISdkOutcome<FunctionCallOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union FunctionDeletedOutcome(FunctionDeletedName, ApiFailure) : ISdkOutcome<FunctionDeletedOutcome>
{
    static FunctionDeletedOutcome ISdkOutcome<FunctionDeletedOutcome>.FromFailure(ApiFailure failure) => failure;
}
