using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TerraScale;

public sealed partial class FunctionsClient
{
    private const string Production = "production";

    private readonly SdkTransport _transport;

    internal FunctionsClient(SdkTransport transport) => _transport = transport;

    private static FunctionsJsonContext Json => FunctionsJsonContext.Default;

    public Task<ListPageOutcome<FunctionSummary>> ListAsync(
        string projectId, FunctionListFilter? filter = null, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<FunctionSummary>, ListPageOutcome<FunctionSummary>>(
            SdkPath.WithQuery(
                FunctionsPath(projectId),
                ("health", filter?.Health is { } health ? EnumText(health) : null),
                ("trigger", filter?.Trigger is { } trigger ? EnumText(trigger) : null),
                ("q", filter?.Query),
                ("database", filter?.Database),
                ("includeDeleted", filter?.IncludeDeleted == true ? "true" : null),
                ("cursor", cursor),
                ("limit", Limit(limit))),
            Json.ItemsResponseFunctionSummary,
            static body => body.ToPage(),
            cancellationToken);

    public Task<FunctionDetailOutcome> CreateAsync(string projectId, CreateFunctionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateFunctionRequest, FunctionDetail, FunctionDetailOutcome>(
            HttpMethod.Post, FunctionsPath(projectId), request, Json.CreateFunctionRequest, Json.FunctionDetail, static body => body, cancellationToken);
    }

    public Task<FunctionDetailOutcome> GetAsync(string projectId, string function, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<FunctionDetail, FunctionDetailOutcome>(FunctionPath(projectId, function), Json.FunctionDetail, static body => body, cancellationToken);

    public Task<FunctionDetailOutcome> UpdateAsync(string projectId, string function, UpdateFunctionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<UpdateFunctionRequest, FunctionDetail, FunctionDetailOutcome>(
            HttpMethod.Patch, FunctionPath(projectId, function), request, Json.UpdateFunctionRequest, Json.FunctionDetail, static body => body, cancellationToken);
    }

    public Task<FunctionSummaryOutcome> DeleteAsync(string projectId, string function, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<FunctionSummary, FunctionSummaryOutcome>(FunctionPath(projectId, function), Json.FunctionSummary, static body => body, cancellationToken);

    public Task<FunctionDetailOutcome> RestoreAsync(string projectId, string function, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<FunctionDetail, FunctionDetailOutcome>($"{FunctionPath(projectId, function)}/restore", Json.FunctionDetail, static body => body, cancellationToken);

    public Task<ListPageOutcome<FunctionVersionSummary>> ListVersionsAsync(
        string projectId, string function, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<FunctionVersionSummary>, ListPageOutcome<FunctionVersionSummary>>(
            SdkPath.WithQuery($"{FunctionPath(projectId, function)}/versions", ("cursor", cursor), ("limit", Limit(limit))),
            Json.ItemsResponseFunctionVersionSummary,
            static body => body.ToPage(),
            cancellationToken);

    public Task<FunctionVersionOutcome> UploadVersionAsync(string projectId, string function, FunctionVersionUpload upload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        return _transport.SendJsonAsync<FunctionVersionDetail, FunctionVersionOutcome>(
            HttpMethod.Post, $"{FunctionPath(projectId, function)}/versions", UploadContent(upload), Json.FunctionVersionDetail, static body => body, cancellationToken);
    }

    public Task<FunctionVersionOutcome> GetVersionAsync(string projectId, string function, string version, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<FunctionVersionDetail, FunctionVersionOutcome>(VersionPath(projectId, function, version), Json.FunctionVersionDetail, static body => body, cancellationToken);

    public Task<FunctionSourcesOutcome> GetSourcesAsync(string projectId, string function, string version, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<FunctionSources, FunctionSourcesOutcome>($"{VersionPath(projectId, function, version)}/source", Json.FunctionSources, static body => body, cancellationToken);

    public Task<FunctionEnvironmentStateOutcome> GetEnvironmentAsync(string projectId, string function, string environment = Production, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<FunctionEnvironmentState, FunctionEnvironmentStateOutcome>(
            EnvironmentPath(projectId, function, environment), Json.FunctionEnvironmentState, static body => body, cancellationToken);

    public Task<FunctionEnvironmentStateOutcome> ActivateAsync(
        string projectId, string function, ActivateFunctionVersionRequest request, string environment = Production, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<ActivateFunctionVersionRequest, FunctionEnvironmentState, FunctionEnvironmentStateOutcome>(
            HttpMethod.Post, $"{EnvironmentPath(projectId, function, environment)}/activate", request, Json.ActivateFunctionVersionRequest, Json.FunctionEnvironmentState, static body => body, cancellationToken);
    }

    public Task<FunctionEnvironmentStateOutcome> UpdateEnvironmentAsync(
        string projectId, string function, UpdateFunctionEnvironmentRequest request, string environment = Production, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<UpdateFunctionEnvironmentRequest, FunctionEnvironmentState, FunctionEnvironmentStateOutcome>(
            HttpMethod.Patch, EnvironmentPath(projectId, function, environment), request, Json.UpdateFunctionEnvironmentRequest, Json.FunctionEnvironmentState, static body => body, cancellationToken);
    }

    public Task<FunctionTestOutcome> TestAsync(string projectId, string function, string handler, TestFunctionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<TestFunctionRequest, FunctionTestResult, FunctionTestOutcome>(
            HttpMethod.Post, $"{HandlerPath(projectId, function, handler)}/test", request, Json.TestFunctionRequest, Json.FunctionTestResult, static body => body, cancellationToken);
    }

    public Task<FunctionCallOutcome> CallAsync<TArgs>(
        string projectId,
        string function,
        string handler,
        TArgs args,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> argsTypeInfo,
        string environment = Production,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default) =>
        CallAsync(projectId, function, handler, JsonSerializer.SerializeToElement(args, argsTypeInfo), environment, idempotencyKey, cancellationToken);

    public Task<FunctionCallOutcome> CallAsync(
        string projectId,
        string function,
        string handler,
        JsonElement args,
        string environment = Production,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var path = SdkPath.WithQuery($"{HandlerPath(projectId, function, handler)}/call", ("environment", string.IsNullOrWhiteSpace(environment) ? Production : environment));
        var body = new StringContent(args.ValueKind == JsonValueKind.Undefined ? "null" : args.GetRawText(), System.Text.Encoding.UTF8, "application/json");
        var headers = idempotencyKey is { Length: > 0 } ? new[] { new KeyValuePair<string, string>("Idempotency-Key", idempotencyKey) } : Array.Empty<KeyValuePair<string, string>>();
        return _transport.SendJsonAsync<JsonElement, FunctionCallOutcome>(
            HttpMethod.Post,
            path,
            body,
            headers,
            Json.JsonElement,
            static value => new FunctionCallResult(value.Clone()),
            cancellationToken);
    }

    private static string FunctionsPath(string projectId) => $"{ProjectsClient.ProjectPath(projectId)}/functions";

    private static string FunctionPath(string projectId, string function) => $"{FunctionsPath(projectId)}/{SdkPath.Segment(function)}";

    private static string VersionPath(string projectId, string function, string version) => $"{FunctionPath(projectId, function)}/versions/{SdkPath.Segment(version)}";

    private static string EnvironmentPath(string projectId, string function, string environment) => $"{FunctionPath(projectId, function)}/environments/{SdkPath.Segment(environment)}";

    private static string HandlerPath(string projectId, string function, string handler) => $"{FunctionPath(projectId, function)}/handlers/{SdkPath.Segment(handler)}";

    private static string Limit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 200);
        return limit.ToString(CultureInfo.InvariantCulture);
    }

    private static string EnumText<T>(T value)
        where T : struct, Enum =>
        JsonSerializer.Serialize(value, typeof(T), Json).Trim('"');

    private static MultipartFormDataContent UploadContent(FunctionVersionUpload upload)
    {
        var content = new MultipartFormDataContent();
        content.Add(Part(upload.Manifest, "application/json"), "manifest", "manifest.json");
        if (upload.Sources is { } sources)
        {
            content.Add(Part(sources, "application/zstd"), "sources", "sources.tar.zst");
        }

        foreach (var part in upload.Build)
        {
            var body = Part(part.Bytes, part.MediaType);
            body.Headers.Add("X-TerraScale-Role", EnumText(part.Role));
            content.Add(body, $"build/{part.Name}", part.Name);
        }

        if (upload.Message is { Length: > 0 } message)
        {
            content.Add(new StringContent(message), "message");
        }

        return content;
    }

    private static ByteArrayContent Part(ReadOnlyMemory<byte> bytes, string mediaType)
    {
        var part = new ByteArrayContent(bytes.ToArray());
        part.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return part;
    }
}
