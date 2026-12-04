using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Projects;

public sealed class WorkspaceView
{
    private readonly DashboardForm form;
    private readonly IQueryCollection query;
    private readonly Dictionary<string, StringValues> page;

    private WorkspaceView(DashboardForm form, IQueryCollection query, Dictionary<string, StringValues> page)
    {
        this.form = form;
        this.query = query;
        this.page = page;
    }

    public string this[string key]
    {
        get
        {
            var fromForm = form[key];
            if (fromForm.Length > 0)
            {
                return fromForm;
            }

            if (query.TryGetValue(key, out var fromQuery) && fromQuery.Count > 0 && fromQuery[0] is { Length: > 0 } queried)
            {
                return queried.Trim();
            }

            return page.TryGetValue(key, out var fromPage) && fromPage.Count > 0 && fromPage[0] is { Length: > 0 } paged ? paged.Trim() : string.Empty;
        }
    }

    public int Number(string key, int fallback, int min, int max) =>
        int.TryParse(this[key], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    public static WorkspaceView FromRequest(HttpContext context, string tabKey) => From(context, tabKey, DashboardForm.Empty);

    public static WorkspaceView From(HttpContext context, string tabKey, DashboardForm form)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(form);
        return new WorkspaceView(form, context.Request.Query, PageQuery(context, tabKey));
    }

    private static Dictionary<string, StringValues> PageQuery(HttpContext context, string tabKey)
    {
        var referer = context.Request.Headers.Referer.ToString();
        if (referer.Length == 0 || !Uri.TryCreate(referer, UriKind.Absolute, out var uri))
        {
            return [];
        }

        var samePage = string.Equals(uri.AbsolutePath.TrimEnd('/'), $"/app/{tabKey}", StringComparison.Ordinal);
        return samePage ? QueryHelpers.ParseQuery(uri.Query) : [];
    }
}
