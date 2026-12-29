using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Mcp;

internal readonly record struct AppsMcpTarget(string ProjectId, string? App, string? KeyProject);
internal readonly union AppsMcpTargetResult(AppsMcpTarget, McpFailure, McpInvalid);

internal sealed class AppsMcpDispatch(McpCatalog catalog, McpPipeline pipeline, RequestAuth auth)
{
    public async ValueTask<AppsMcpTargetResult> ResolveTargetAsync(
        HttpContext context,
        JsonElement args,
        bool requireApp,
        CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        if (caller is UnauthorizedCaller)
        {
            return new McpFailure(new
            {
                status = StatusCodes.Status401Unauthorized,
                code = "unauthorized",
                message = "Call login or send a bearer token.",
            });
        }

        var keyProject = caller is AuthenticatedApiKey api ? api.ProjectId : null;
        var projectId = args.Text("project_id")
            ?? context.Request.Headers[McpPipeline.ProjectHeader].FirstOrDefault()
            ?? keyProject;

        if (string.IsNullOrWhiteSpace(projectId))
        {
            return new McpInvalid("Select a project with project_id or X-TerraScale-Project.");
        }

        if (!requireApp)
        {
            return new AppsMcpTarget(projectId, null, keyProject);
        }

        var app = args.Text("app");
        if (!AppOrigins.IsValidName(app))
        {
            return new McpInvalid("app must be 1-32 lowercase letters, digits, or hyphens, starting with a letter and ending with a letter or digit.");
        }

        return new AppsMcpTarget(projectId, app, keyProject);
    }

    public async Task<McpResponse?> SendAsync(
        HttpContext context,
        string method,
        string route,
        object args,
        string? keyProject)
    {
        var index = await catalog.GetAsync();
        if (index.FindRoute(method, route) is not { } operation)
        {
            return null;
        }

        return await pipeline.SendAsync(
            context,
            operation,
            JsonSerializer.SerializeToElement(args, ServerJson.Options),
            default,
            keyProject);
    }

    public static McpFailure? RequireConfirmation(JsonElement args, string action, AppsMcpTarget target, object details)
    {
        if (args.Field("confirm").ValueKind == JsonValueKind.True)
        {
            return null;
        }

        return new McpFailure(new
        {
            status = StatusCodes.Status409Conflict,
            code = "confirmation_required",
            confirmationRequired = true,
            action,
            target = new { projectId = target.ProjectId, app = target.App },
            details,
            message = "This action changes app state. Review target and details, then re-run with confirm: true.",
        });
    }

    public static McpFailure Unavailable(string feature) => new(new
    {
        status = StatusCodes.Status503ServiceUnavailable,
        code = "feature_unavailable",
        message = $"{feature} is not enabled on this server.",
    });
}
