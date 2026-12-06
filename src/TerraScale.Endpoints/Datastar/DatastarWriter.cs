using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Primitives;
using StarFederation.Datastar;
using TerraScale.Endpoints.Razor;
using SdkExecuteScriptOptions = StarFederation.Datastar.DependencyInjection.ExecuteScriptOptions;
using SdkPatchElementsOptions = StarFederation.Datastar.DependencyInjection.PatchElementsOptions;
using SdkPatchSignalsOptions = StarFederation.Datastar.DependencyInjection.PatchSignalsOptions;
using SdkRemoveElementOptions = StarFederation.Datastar.DependencyInjection.RemoveElementOptions;
using SdkSse = StarFederation.Datastar.FSharp.ServerSentEventGenerator;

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

public sealed class DatastarWriter : IDisposable
{
    public const string PatchElementsEvent = "datastar-patch-elements";
    public const string PatchSignalsEvent = "datastar-patch-signals";

    internal static readonly KeyValuePair<string, StringValues>[] StreamHeaders =
    [
        new("X-Accel-Buffering", "no"),
    ];

    private readonly HttpResponse response;
    private readonly RazorFragmentRenderer renderer;
    private readonly JsonSerializerOptions json;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool closed;

    public DatastarWriter(HttpResponse response, RazorFragmentRenderer renderer, JsonSerializerOptions json)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(json);
        this.response = response;
        this.renderer = renderer;
        this.json = json;
    }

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

    public async ValueTask PatchElementsAsync(
        string html,
        string? selector,
        DatastarPatchMode mode,
        string? eventId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        ValidateTarget(selector, mode, eventId);
        var options = new SdkPatchElementsOptions
        {
            Selector = selector is { Length: > 0 } ? selector : null,
            PatchMode = ToSdkMode(mode),
            EventId = eventId is { Length: > 0 } ? eventId : null,
        };
        await WriteAsync(
            token => SdkSse.PatchElementsAsync(response, html, options, token),
            cancellationToken).ConfigureAwait(false);
    }

    public ValueTask RemoveElementsAsync(string selector, CancellationToken cancellationToken = default) =>
        RemoveElementsAsync(selector, eventId: null, cancellationToken);

    public async ValueTask RemoveElementsAsync(string selector, string? eventId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        ValidateSingleLine(selector, nameof(selector));
        ValidateSingleLine(eventId, nameof(eventId));
        var options = new SdkRemoveElementOptions
        {
            EventId = eventId is { Length: > 0 } ? eventId : null,
        };
        await WriteAsync(
            token => SdkSse.RemoveElementAsync(response, selector, options, token),
            cancellationToken).ConfigureAwait(false);
    }

    public ValueTask PatchSignalsAsync(object signals, bool onlyIfMissing = false, CancellationToken cancellationToken = default) =>
        PatchSignalsAsync(signals, onlyIfMissing, eventId: null, cancellationToken);

    public async ValueTask PatchSignalsAsync(object signals, bool onlyIfMissing, string? eventId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signals);
        ValidateSingleLine(eventId, nameof(eventId));
        var payload = signals as string ?? JsonSerializer.Serialize(signals, EndpointJson.GetTypeInfo(json, signals.GetType()));
        var options = new SdkPatchSignalsOptions
        {
            OnlyIfMissing = onlyIfMissing,
            EventId = eventId is { Length: > 0 } ? eventId : null,
        };
        await WriteAsync(
            token => SdkSse.PatchSignalsAsync(response, payload, options, token),
            cancellationToken).ConfigureAwait(false);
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

    public async ValueTask ExecuteScriptAsync(string script, bool autoRemove = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        if (script.Contains("</script", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Datastar script must not contain a closing </script tag.", nameof(script));
        }

        var options = new SdkExecuteScriptOptions
        {
            AutoRemove = autoRemove,
        };
        await WriteAsync(
            token => SdkSse.ExecuteScriptAsync(response, script, options, token),
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask HeartbeatAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (closed)
            {
                return;
            }

            var writer = response.BodyWriter;
            writer.Write(": heartbeat\n\n"u8);
            var flushed = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (flushed.IsCompleted || flushed.IsCanceled)
            {
                closed = true;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose() => gate.Dispose();

    public static string ModeName(DatastarPatchMode mode) => Consts.EnumToString(ToSdkMode(mode));

    private async ValueTask WriteAsync(Func<CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (closed)
            {
                return;
            }

            await write(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static ElementPatchMode ToSdkMode(DatastarPatchMode mode) => mode switch
    {
        DatastarPatchMode.Outer => ElementPatchMode.Outer,
        DatastarPatchMode.Inner => ElementPatchMode.Inner,
        DatastarPatchMode.Replace => ElementPatchMode.Replace,
        DatastarPatchMode.Prepend => ElementPatchMode.Prepend,
        DatastarPatchMode.Append => ElementPatchMode.Append,
        DatastarPatchMode.Before => ElementPatchMode.Before,
        DatastarPatchMode.After => ElementPatchMode.After,
        DatastarPatchMode.Remove => ElementPatchMode.Remove,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown Datastar patch mode."),
    };

    private static void ValidateTarget(string? selector, DatastarPatchMode mode, string? eventId)
    {
        var name = ModeName(mode);
        if (string.IsNullOrWhiteSpace(selector) && mode is not (DatastarPatchMode.Outer or DatastarPatchMode.Replace))
        {
            throw new ArgumentException($"A non-empty selector is required for Datastar patch mode '{name}'.", nameof(selector));
        }

        ValidateSingleLine(selector, nameof(selector));
        ValidateSingleLine(eventId, nameof(eventId));
    }

    private static void ValidateSingleLine(string? value, string paramName)
    {
        if (value is not null && value.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException($"The Datastar {paramName} must be a single line.", paramName);
        }
    }
}
