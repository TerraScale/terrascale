using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Projects;

public delegate ValueTask WorkspaceRender(DatastarWriter writer, DashboardError? error, CancellationToken cancellationToken);

public static class WorkspaceResponses
{
    public static DatastarResponse Success(string title, string message, WorkspaceRender render, string? resetFormId = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        return DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            await render(writer, null, cancellationToken);
            if (resetFormId is { Length: > 0 })
            {
                await DashboardResponses.ResetFormAsync(writer, resetFormId, cancellationToken);
            }

            await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, message, title, cancellationToken);
        });
    }

    public static DatastarResponse Failure(ApiFailure failure, WorkspaceRender render) =>
        Failure(DashboardErrorMapper.Map(failure), render);

    public static DatastarResponse Failure(DashboardError error, WorkspaceRender render)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(render);
        return DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            await render(writer, error, cancellationToken);
            await DashboardResponses.PatchToastAsync(writer, error.Tone, error.Message, error.Title, cancellationToken);
        });
    }

    public static DatastarResponse Invalid(string message) => DashboardResponses.Toast(DashboardTones.Warn, message, "Check the details");

    public static DashboardError InvalidError(string message) =>
        new("Check the details", message, StatusCodes.Status400BadRequest, DashboardTones.Warn, ApiErrorCodes.ValidationError, null);

    public static bool IsConflict(ApiFailure failure) => failure switch
    {
        Conflict => true,
        ValidationFailed => false,
        Unauthorized => false,
        PlanLimitExceeded => false,
        Forbidden => false,
        NotFound => false,
        PayloadTooLarge => false,
        RateLimited => false,
        ServiceUnavailable => false,
        ServerFailure => false,
        UnexpectedResponse => false,
        TransportFailure => false,
        RequestTimedOut => false,
    };
}

public static class WorkspaceExpressions
{
    public static string Post(string url) => $"@post({DashboardJson.JsString(url)}, {{contentType: 'form', requestCancellation: 'disabled'}})";

    public static string ConfirmPost(string url, string question, string title = "Are you sure?", string label = "Confirm", bool danger = true) =>
        DashboardConfirm.Guard(Post(url), title, question, label, danger);

    public static string Get(string url) => $"@get({DashboardJson.JsString(url)})";

    public static string WithQuery(string url, params ReadOnlySpan<(string Name, string? Value)> values)
    {
        ArgumentNullException.ThrowIfNull(url);
        var builder = new System.Text.StringBuilder(url);
        var separator = url.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        foreach (var (name, value) in values)
        {
            if (value is not { Length: > 0 })
            {
                continue;
            }

            builder.Append(separator).Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        return builder.ToString();
    }

    public static string PathSegments(string key) =>
        string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
}

public static class WorkspaceJson
{
    public static JsonSerializerOptions Pretty { get; } = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Format(JsonElement element) => JsonSerializer.Serialize(element, Pretty);

    public static string Format(IReadOnlyDictionary<string, JsonElement> values) => JsonSerializer.Serialize(values, Pretty);
}
