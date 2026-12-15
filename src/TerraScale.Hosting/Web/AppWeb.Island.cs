using Microsoft.AspNetCore.Http;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components.Apps;

namespace TerraScale.Hosting;

public sealed partial class AppWeb
{
    private async Task PageAsync(HttpContext context, AppKey key, AppExecution execution, Dictionary<string, object?> parameters)
    {
        var status = execution.Reply.Status;
        if (status is >= 200 and < 300 && execution.Version.Length != 0
            && await apps.BrowserEntryAsync(key, execution.Version, context.RequestAborted) is { } entry)
        {
            context.Response.Headers.ContentSecurityPolicy = BrowserPagePolicy;
            parameters[nameof(AppPageView.Island)] = entry;
        }

        await RazorResults.Page<AppPageView>(parameters, status).ExecuteAsync(context);
    }
}
