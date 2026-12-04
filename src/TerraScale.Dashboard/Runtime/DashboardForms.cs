namespace TerraScale.Dashboard.Runtime;

public sealed class DashboardForm(IFormCollection? form)
{
    public static readonly DashboardForm Empty = new(null);

    public string this[string name] =>
        form is not null && form.TryGetValue(name, out var values) && values.Count > 0 && values[0] is { } value ? value.Trim() : string.Empty;

    public string Raw(string name) =>
        form is not null && form.TryGetValue(name, out var values) && values.Count > 0 && values[0] is { } value ? value : string.Empty;

    public static async ValueTask<DashboardForm> ReadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.HasFormContentType
            ? new DashboardForm(await context.Request.ReadFormAsync(cancellationToken))
            : Empty;
    }
}
