using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Ui.Components.Apps;

namespace TerraScale.Hosting;

public static class HostingJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 40,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };
}

public static class HostingLimits
{
    public const int MaxPackageBytes = 1024 * 1024;
    public const int MaxComponentBytes = 4 * MaxPackageBytes;
    public const int MaxStateBytes = 128 * 1024;
    public const int MaxRequestBytes = 64 * 1024;
    public const int MaxResponseBytes = 512 * 1024;
    public const int MaxReleases = 8;
    public const int MaxApps = 10;
    public const int MaxQueues = 8;
}

public sealed record AppKey(string ProjectId, string Name)
{
    public string Id => $"{ProjectId}_{Name}";
}

public sealed record HostingError(int Status, string Code, string Message)
{
    public static HostingError Invalid(string message) => new(400, "invalid_app", message);
    public static HostingError Missing() => new(404, "app_not_found", "The application or release was not found.");
    public static HostingError Conflict() => new(409, "app_conflict", "The application changed. Refresh and try again.");
    public static HostingError DataConflict() => new(409, "app_data_conflict", "The data changed before this change was saved. Reload it and try again.");
    public static HostingError Storage() => new(503, "app_storage_unavailable", "Application storage is unavailable.");
    public static HostingError Busy() => new(503, "app_busy", "Application capacity is temporarily unavailable.");
    public static HostingError Failed() => new(502, "app_failed", "The application did not complete the request.");
}

public readonly record struct HostingSuccess;
public readonly union HostingResult(HostingSuccess, HostingError);
public sealed record AppDatabase(string Name, string Id, bool ReadOnly);
public sealed record AppRelease(string Version, DateTimeOffset CreatedAt, int Bytes, AppDatabase? Database = null,
    IReadOnlyList<string>? Queues = null);
public sealed record HostedAppInfo(string ProjectId, string Name, string Url, string Version, DateTimeOffset UpdatedAt, IReadOnlyList<AppRelease> Releases);
public sealed record HostedAppList(IReadOnlyList<HostedAppInfo> Items);
public sealed record DeployAppRequest(byte[] Component, string? ExpectedVersion = null, string? Database = null, bool ReadOnly = false,
    bool CreateOnly = false, IReadOnlyList<string>? Queues = null);
public sealed record AppQueueMessage(string Queue, string Id, JsonElement Body, string? Group, int Attempt, DateTimeOffset EnqueuedAt);
public sealed record InvokeAppRequest(string Path, string Body, string? ExpectedVersion = null);
public sealed record InvokeAppResponse(int Status, string Body, string Format, string Version);
public sealed record RollbackAppRequest(string? Version = null, string? ExpectedVersion = null);
public readonly union HostedAppResult(HostedAppInfo, HostingError);
public readonly union HostedListResult(HostedAppList, HostingError);

public sealed record AppRequest(
    string Method,
    string Path,
    string Action,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyDictionary<string, string> State,
    string Body,
    string UserId = "",
    long UnixTime = 0,
    bool IsAdmin = false,
    string InvocationId = "",
    string Partition = "",
    IReadOnlyDictionary<string, string>? Shared = null,
    bool HasDatabase = false,
    AppDocuments? Documents = null,
    string PaymentMode = "",
    AppPayment? Payment = null,
    AppFileList? Uploads = null,
    IReadOnlyList<AppDocuments>? Results = null,
    string Host = "",
    string PathBase = "",
    long UnixTimeMs = 0,
    AppQueueMessage? Message = null);

public sealed record AppReply(
    AppPage? Page = null,
    Dictionary<string, string>? State = null,
    string? Body = null,
    string? Format = null,
    int Status = 200,
    string? Partition = null,
    AppQuery? Query = null,
    AppWrite? Write = null,
    string? Filename = null,
    string? ListUploads = null,
    AppAttachment? Attachment = null,
    AppTextFile? SaveFile = null,
    IReadOnlyList<AppQuery>? Queries = null,
    IReadOnlyList<AppWrite>? Writes = null);

public readonly union AppReplyResult(AppReply, HostingError);
