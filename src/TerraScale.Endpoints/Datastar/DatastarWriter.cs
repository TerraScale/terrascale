using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Endpoints.Datastar;

public enum DatastarPatchMode
{
    Outer,
    Inner,
    Replace,
    Prepend,
    Append,
    Before,
    After,
    Remove,
}

public sealed class DatastarWriter
{
    public const string PatchElementsEvent = "datastar-patch-elements";
    public const string PatchSignalsEvent = "datastar-patch-signals";

    private static readonly string[] ModeNames = ["outer", "inner", "replace", "prepend", "append", "before", "after", "remove"];

    private readonly RazorFragmentRenderer renderer;
    private readonly JsonSerializerOptions json;

    public DatastarWriter(SseClient sse, RazorFragmentRenderer renderer, JsonSerializerOptions json)
    {
        ArgumentNullException.ThrowIfNull(sse);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(json);
        Sse = sse;
        this.renderer = renderer;
        this.json = json;
    }

    public SseClient Sse { get; }

    public ValueTask PatchComponentAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        IReadOnlyDictionary<string, object?>? parameters = null,
        string? selector = null,
        DatastarPatchMode mode = DatastarPatchMode.Outer,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent =>
        PatchComponentAsync<TComponent>(parameters, selector, mode, eventId: null, cancellationToken);

    public async ValueTask PatchComponentAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        IReadOnlyDictionary<string, object?>? parameters,
        string? selector,
        DatastarPatchMode mode,
        string? eventId,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        var html = await renderer.RenderAsync<TComponent>(parameters, cancellationToken).ConfigureAwait(false);
        await PatchElementsAsync(html, selector, mode, eventId, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask PatchElementsAsync(
        string html,
        string? selector = null,
        DatastarPatchMode mode = DatastarPatchMode.Outer,
        CancellationToken cancellationToken = default) =>
        PatchElementsAsync(html, selector, mode, eventId: null, cancellationToken);

    public ValueTask PatchElementsAsync(
        string html,
        string? selector,
        DatastarPatchMode mode,
        string? eventId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        List<string> lines = [];
        AddTarget(lines, selector, mode);
        foreach (var line in html.ReplaceLineEndings("\n").Split('\n'))
        {
            lines.Add("elements " + line);
        }

        return new(Sse.SendEventAsync(PatchElementsEvent, lines, eventId, cancellationToken: cancellationToken));
    }

    public ValueTask RemoveElementsAsync(string selector, CancellationToken cancellationToken = default) =>
        RemoveElementsAsync(selector, eventId: null, cancellationToken);

    public ValueTask RemoveElementsAsync(string selector, string? eventId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        List<string> lines = [];
        AddTarget(lines, selector, DatastarPatchMode.Remove);
        return new(Sse.SendEventAsync(PatchElementsEvent, lines, eventId, cancellationToken: cancellationToken));
    }

    public ValueTask PatchSignalsAsync(object signals, bool onlyIfMissing = false, CancellationToken cancellationToken = default) =>
        PatchSignalsAsync(signals, onlyIfMissing, eventId: null, cancellationToken);

    public ValueTask PatchSignalsAsync(object signals, bool onlyIfMissing, string? eventId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signals);
        var payload = signals as string ?? JsonSerializer.Serialize(signals, EndpointJson.GetTypeInfo(json, signals.GetType()));
        List<string> lines = [];
        if (onlyIfMissing)
        {
            lines.Add("onlyIfMissing true");
        }

        foreach (var line in payload.ReplaceLineEndings("\n").Split('\n'))
        {
            lines.Add("signals " + line);
        }

        return new(Sse.SendEventAsync(PatchSignalsEvent, lines, eventId, cancellationToken: cancellationToken));
    }

    public static bool IsSafeRedirect(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.AsSpan().IndexOfAny('\r', '\n') >= 0 || url.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        if (url[0] == '/')
        {
            return url.Length == 1 || (url[1] != '/' && url[1] != '\\');
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var absolute)
            && (absolute.Scheme == Uri.UriSchemeHttps || absolute.Scheme == Uri.UriSchemeHttp)
            && url.StartsWith(absolute.Scheme + "://", StringComparison.OrdinalIgnoreCase);
    }

    public ValueTask RedirectAsync(string url, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!IsSafeRedirect(url))
        {
            throw new ArgumentException("Datastar redirects must be a relative path or an absolute http(s) URL.", nameof(url));
        }

        return ExecuteScriptAsync($"window.location.assign(\"{JsonEncodedText.Encode(url)}\");", autoRemove: true, cancellationToken);
    }

    public ValueTask ExecuteScriptAsync(string script, bool autoRemove = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        if (script.Contains("</script", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Datastar script must not contain a closing </script tag.", nameof(script));
        }

        var open = autoRemove ? "<script data-effect=\"el.remove()\">" : "<script>";
        return PatchElementsAsync(open + script + "</script>", "body", DatastarPatchMode.Append, cancellationToken);
    }

    public ValueTask HeartbeatAsync(CancellationToken cancellationToken = default) =>
        new(Sse.CommentAsync("heartbeat", cancellationToken));

    public static string ModeName(DatastarPatchMode mode) =>
        (uint)mode < (uint)ModeNames.Length
            ? ModeNames[(int)mode]
            : throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown Datastar patch mode.");

    private static void AddTarget(List<string> lines, string? selector, DatastarPatchMode mode)
    {
        var name = ModeName(mode);
        if (string.IsNullOrWhiteSpace(selector) && mode is not (DatastarPatchMode.Outer or DatastarPatchMode.Replace))
        {
            throw new ArgumentException($"A non-empty selector is required for Datastar patch mode '{name}'.", nameof(selector));
        }

        if (ContainsLineBreak(selector))
        {
            throw new ArgumentException("The Datastar selector must be a single line.", nameof(selector));
        }

        if (selector is { Length: > 0 })
        {
            lines.Add("selector " + selector);
        }

        if (mode != DatastarPatchMode.Outer)
        {
            lines.Add("mode " + name);
        }
    }

    private static bool ContainsLineBreak(string? value) => value is not null && value.AsSpan().IndexOfAny('\r', '\n') >= 0;
}
