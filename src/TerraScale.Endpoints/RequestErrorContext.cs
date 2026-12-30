namespace TerraScale.Endpoints;

public static class RequestErrorContext
{
    public const string UnknownCode = "unknown";

    private const string ItemKey = "ts.errors.code";

    public static void SetCode(HttpContext context, string code)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[ItemKey] = code;
    }

    public static string GetCode(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(ItemKey, out var value) && value is string code && code.Length > 0
            ? code
            : UnknownCode;
    }
}
