using System.Text.Json.Serialization;

namespace TerraScale.Server.Features.Errors;

[JsonConverter(typeof(JsonStringEnumConverter<ErrorGroupKind>))]
public enum ErrorGroupKind
{
    [JsonStringEnumMemberName("log")] Log,
    [JsonStringEnumMemberName("request")] Request,
    [JsonStringEnumMemberName("metric")] Metric,
}

[JsonConverter(typeof(JsonStringEnumConverter<ErrorLevel>))]
public enum ErrorLevel
{
    [JsonStringEnumMemberName("info")] Info,
    [JsonStringEnumMemberName("warning")] Warning,
    [JsonStringEnumMemberName("error")] Error,
    [JsonStringEnumMemberName("critical")] Critical,
}

public sealed record ErrorGroup(
    string Fingerprint,
    ErrorGroupKind Kind,
    ErrorLevel Level,
    string Title,
    long Count,
    long FirstAt,
    long LastAt,
    string? Category = null,
    int? EventId = null,
    string? ExceptionType = null,
    string? Culprit = null,
    string? ProjectId = null,
    string? Method = null,
    string? Route = null,
    int? StatusCode = null,
    string? Code = null,
    string? Subject = null);

public sealed record ErrorReport(
    string Service,
    string BootId,
    string Version,
    long Ts,
    long DroppedGroups,
    IReadOnlyList<ErrorGroup> Groups);
