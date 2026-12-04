using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Web.WebShared;

public static class DatastarSse
{
    private const string OuterMode = "outer";
    private const string ToastRegionOpen = "<div id=\"toast-region\" class=\"toast-region\" aria-live=\"polite\">";

    public static IResult Stream(Func<SseClient, CancellationToken, Task> handler) => Sse.Stream(handler);

    public static Task PatchElementsAsync(
        SseClient sse,
        string html,
        string? selector = null,
        string mode = OuterMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sse);
        ArgumentNullException.ThrowIfNull(html);
        List<string> lines = [];
        if (selector is { Length: > 0 })
        {
            lines.Add($"selector {selector}");
        }

        if (mode != OuterMode)
        {
            lines.Add($"mode {mode}");
        }

        foreach (var line in html.Split('\n'))
        {
            lines.Add($"elements {line.TrimEnd('\r')}");
        }

        return sse.SendEventAsync("datastar-patch-elements", lines, cancellationToken: cancellationToken);
    }

    public static Task PatchSignalsAsync(
        SseClient sse,
        string signalsJson,
        bool onlyIfMissing = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sse);
        ArgumentNullException.ThrowIfNull(signalsJson);
        List<string> lines = [];
        if (onlyIfMissing)
        {
            lines.Add("onlyIfMissing true");
        }

        foreach (var line in signalsJson.Split('\n'))
        {
            lines.Add($"signals {line.TrimEnd('\r')}");
        }

        return sse.SendEventAsync("datastar-patch-signals", lines, cancellationToken: cancellationToken);
    }

    public static Task RedirectAsync(SseClient sse, string url, CancellationToken cancellationToken = default) =>
        PatchElementsAsync(
            sse,
            $"<script data-effect=\"el.remove()\">window.location.assign({WebHtml.JsString(url)});</script>",
            selector: "body",
            mode: "append",
            cancellationToken: cancellationToken);

    public static Task PatchToastAsync(SseClient sse, string kind, string message, CancellationToken cancellationToken = default) =>
        PatchElementsAsync(
            sse,
            $"{ToastRegionOpen}<div class=\"toast toast-{WebHtml.Enc(kind)}\"><span>{WebHtml.Enc(message)}</span>"
                + "<button type=\"button\" class=\"btn btn-ghost btn-sm\" data-on:click=\"el.parentElement.remove()\">Dismiss</button>"
                + "</div></div>",
            cancellationToken: cancellationToken);

    public static Task ClearToastAsync(SseClient sse, CancellationToken cancellationToken = default) =>
        PatchElementsAsync(sse, $"{ToastRegionOpen}</div>", cancellationToken: cancellationToken);
}
