namespace TerraScale.Ui.Runtime;

public static class FirstPaint
{
    public const string RequestHeader = "X-TerraScale-First-Paint";
    public const string RefreshHeader = "X-TerraScale-Refresh";
    public const string PendingReason = "this server is asking the other servers right now";

    private static readonly object PaintKey = new();
    private static readonly object RefreshKey = new();

    public static void Begin(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[PaintKey] = true;
    }

    public static bool NeedsRefresh(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.ContainsKey(RefreshKey);
    }

    public static void Report(HttpContext context, bool refresh)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (refresh)
        {
            context.Response.Headers[RefreshHeader] = "1";
        }
    }

    internal static bool IsPainting(HttpContext context) => context.Items.ContainsKey(PaintKey);

    internal static void NoteRefresh(HttpContext context) => context.Items[RefreshKey] = true;
}
