namespace TerraScale.Dashboard.Runtime;

public sealed class WorkspaceView
{
    private readonly DashboardForm form;
    private readonly IQueryCollection query;

    private WorkspaceView(DashboardForm form, IQueryCollection query)
    {
        this.form = form;
        this.query = query;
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

            return QueryValue(key).Trim();
        }
    }

    public string Raw(string key) => form.Raw(key) is { Length: > 0 } posted ? posted : QueryValue(key);

    private string QueryValue(string key) =>
        query.TryGetValue(key, out var values) && values.Count > 0 && values[0] is { } value ? value : string.Empty;

    public int Number(string key, int fallback, int min, int max) =>
        int.TryParse(this[key], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max)
            : fallback;

    public static WorkspaceView FromRequest(HttpContext context, string tabKey) => From(context, tabKey, DashboardForm.Empty);

    public static WorkspaceView FromQuery(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return new WorkspaceView(DashboardForm.Empty, query);
    }

    public static WorkspaceView From(HttpContext context, string tabKey, DashboardForm form)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(form);
        ArgumentException.ThrowIfNullOrWhiteSpace(tabKey);
        return new WorkspaceView(form, context.Request.Query);
    }
}
