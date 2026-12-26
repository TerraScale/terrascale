namespace TerraScale.Ui.Runtime;

public sealed class DashboardForm(IFormCollection? form)
{
    public static readonly DashboardForm Empty = new(null);

    public string this[string name] =>
        form is not null && form.TryGetValue(name, out var values) && values.Count > 0 && values[0] is { } value ? value.Trim() : string.Empty;

    public bool Contains(string name) => form?.ContainsKey(name) == true;

    public string Raw(string name) =>
        form is not null && form.TryGetValue(name, out var values) && values.Count > 0 && values[0] is { } value ? value : string.Empty;

    public IReadOnlyList<string> All(string name)
    {
        if (form is null || !form.TryGetValue(name, out var values) || values.Count == 0)
        {
            return [];
        }

        var result = new List<string>(values.Count);
        foreach (var raw in values)
        {
            var trimmed = raw?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    public DashboardForm With(string name, string value)
    {
        var values = form is null
            ? new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(StringComparer.OrdinalIgnoreCase)
            : form.ToDictionary(static item => item.Key, static item => item.Value, StringComparer.OrdinalIgnoreCase);
        values[name] = value;
        return new DashboardForm(new FormCollection(values));
    }

    public static async ValueTask<DashboardForm> ReadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.HasFormContentType
            ? new DashboardForm(await context.Request.ReadFormAsync(cancellationToken))
            : Empty;
    }
}
