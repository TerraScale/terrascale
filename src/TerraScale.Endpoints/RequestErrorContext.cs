namespace TerraScale.Endpoints;

public static class RequestErrorContext
{
    public const string UnknownCode = "unknown";

    private const string ItemKey = "ts.errors.code";
    private const string AnsweredElsewhereKey = "ts.errors.answered_elsewhere";

    public static void SetCode(HttpContext context, string code)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[ItemKey] = code;
    }

    public static void MarkAnsweredElsewhere(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[AnsweredElsewhereKey] = AnsweredElsewhereKey;
    }

    public static bool IsAnsweredElsewhere(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.ContainsKey(AnsweredElsewhereKey);
    }

    public static string GetCode(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(ItemKey, out var value) && value is string code && code.Length > 0
            ? code
            : UnknownCode;
    }
}
