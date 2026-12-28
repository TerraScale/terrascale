namespace TerraScale.Dashboard.Pages.Functions.Models;

public static class FunctionsQuery
{
    public static string? Key(Enum? value) => value is null ? null : System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    public static FunctionInvocationStatus? Status(string? value) => value switch
    {
        "ok" => FunctionInvocationStatus.Ok,
        "user_error" => FunctionInvocationStatus.UserError,
        "failed" => FunctionInvocationStatus.Failed,
        "limit_exceeded" => FunctionInvocationStatus.LimitExceeded,
        "cancelled" => FunctionInvocationStatus.Cancelled,
        _ => null,
    };

    public static FunctionTriggerKind? Trigger(string? value) => value switch
    {
        "call" => FunctionTriggerKind.Call,
        "http" => FunctionTriggerKind.Http,
        "schedule" => FunctionTriggerKind.Schedule,
        "change" => FunctionTriggerKind.Change,
        "queue" => FunctionTriggerKind.Queue,
        "job" => FunctionTriggerKind.Job,
        "test" => FunctionTriggerKind.Test,
        _ => null,
    };

    public static FunctionHealth? Health(string? value) => value switch
    {
        "healthy" => FunctionHealth.Healthy,
        "failing" => FunctionHealth.Failing,
        "paused" => FunctionHealth.Paused,
        "never_run" => FunctionHealth.NeverRun,
        _ => null,
    };

    public static FunctionMetricsRange Range(string? value) => value switch
    {
        "1h" => FunctionMetricsRange.Hour,
        "7d" => FunctionMetricsRange.Week,
        "30d" => FunctionMetricsRange.Month,
        _ => FunctionMetricsRange.Day,
    };

    public static string RangeKey(FunctionMetricsRange range) => range switch
    {
        FunctionMetricsRange.Hour => "1h",
        FunctionMetricsRange.Day => "24h",
        FunctionMetricsRange.Week => "7d",
        FunctionMetricsRange.Month => "30d",
        _ => throw new ArgumentOutOfRangeException(nameof(range)),
    };
}
