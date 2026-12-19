using System.Text.Json;
using Microsoft.AspNetCore.Components;
using TerraScale.Ui.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Ui.Runtime;

public static class DashboardResponses
{
    public static DatastarResponse Toast(string tone, string message, string? title = null) =>
        DatastarResults.Stream((writer, cancellationToken) => PatchToastAsync(writer, tone, message, title, cancellationToken));

    public static DatastarResponse ClearToast() =>
        DatastarResults.Patch<Toast>(Parameters((nameof(Components.Toast.Message), string.Empty)), DashboardTabs.ToastSelector);

    public static DatastarResponse SignInRedirect(string returnPath, bool sessionEnded = false) =>
        DatastarResults.Redirect(DashboardUrls.LoginFor(returnPath, sessionEnded));

    public static DatastarResponse Unavailable(DashboardUnavailable unavailable) => DashboardErrorMapper.Toast(unavailable.Failure);

    public static DatastarResponse FromSession(DashboardSessionOutcome outcome, string returnPath, Func<DashboardUser, DatastarResponse> onUser)
    {
        ArgumentNullException.ThrowIfNull(onUser);
        return outcome switch
        {
            DashboardUser user => onUser(user),
            DashboardAnonymous anonymous => SignInRedirect(returnPath, anonymous.SessionEnded),
            DashboardUnavailable unavailable => Unavailable(unavailable),
        };
    }

    public static ValueTask PatchToastAsync(
        DatastarWriter writer,
        string tone,
        string message,
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchComponentAsync<Toast>(
            Parameters(
                (nameof(Components.Toast.Tone), tone),
                (nameof(Components.Toast.Message), message),
                (nameof(Components.Toast.Title), title)),
            DashboardTabs.ToastSelector,
            DatastarPatchMode.Outer,
            cancellationToken);
    }

    public static ValueTask ResetFormAsync(DatastarWriter writer, string formId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrWhiteSpace(formId);
        return writer.ExecuteScriptAsync($"document.getElementById({DashboardJson.JsString(formId)})?.reset();", autoRemove: true, cancellationToken);
    }

    public static string CopyText(string sourceExpression, string label = "Copy") =>
        CopyString($"({sourceExpression}).textContent.trim()", label);

    public static string CopyString(string valueExpression, string label = "Copy")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(valueExpression);
        var restore = DashboardJson.JsString(label);
        return $"(navigator.clipboard ? navigator.clipboard.writeText({valueExpression}) : Promise.reject(new Error('clipboard unavailable')))"
            + $".then(() => {{ const target = el.querySelector('[data-copy-label]') || el; target.textContent = 'Copied'; el.classList.add('is-copied'); setTimeout(() => {{ target.textContent = {restore}; el.classList.remove('is-copied'); }}, 1800); }})"
            + $".catch(() => {{ const target = el.querySelector('[data-copy-label]') || el; target.textContent = 'Copy failed'; setTimeout(() => target.textContent = {restore}, 2400); }})";
    }

    public static ValueTask RepointStreamAsync(DatastarWriter writer, string? streamUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchComponentAsync<LiveLink>(
            Parameters(
                (nameof(LiveLink.Id), DashboardTabs.LinkId),
                (nameof(LiveLink.StreamUrl), streamUrl),
                (nameof(LiveLink.LoadingSignal), DashboardTabs.LoadingSignal),
                (nameof(LiveLink.FailedSignal), DashboardTabs.FailedSignal)),
            DashboardTabs.LinkSelector,
            DatastarPatchMode.Outer,
            cancellationToken);
    }

    public static ValueTask ReplaceUrlAsync(DatastarWriter writer, string url, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        return writer.ExecuteScriptAsync($"history.replaceState(null, '', {DashboardJson.JsString(url)});", autoRemove: true, cancellationToken);
    }

    private static readonly string RenderedSignals = $"{{\"{DashboardTabs.LoadingSignal}\":false,\"{DashboardTabs.FailedSignal}\":false}}";

    public static ValueTask TabLoadedAsync(DatastarWriter writer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchSignalsAsync(RenderedSignals, cancellationToken: cancellationToken);
    }

    public static async ValueTask TabFailedAsync(DatastarWriter writer, DashboardError error, string retryUrl, bool stopStream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(error);
        await PatchTabAsync<ErrorBanner>(
            writer,
            Parameters((nameof(ErrorBanner.Error), error), (nameof(ErrorBanner.RetryUrl), retryUrl), (nameof(ErrorBanner.Id), "ts-tab-error")),
            cancellationToken);
        await TabLoadedAsync(writer, cancellationToken);
        if (stopStream)
        {
            await RepointStreamAsync(writer, null, cancellationToken);
        }
    }

    public static DatastarResponse ThenReset(DatastarResponse response, string formId)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.Then((writer, cancellationToken) => ResetFormAsync(writer, formId, cancellationToken));
    }

    public const string EscapeCloses = "evt.key === 'Escape' && el.remove()";

    public static ValueTask PatchTabAsync<TComponent>(
        DatastarWriter writer,
        IReadOnlyDictionary<string, object?>? parameters,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchComponentAsync<TComponent>(parameters, DashboardTabs.TargetSelector, DatastarPatchMode.Inner, cancellationToken);
    }

    public static IReadOnlyDictionary<string, object?> Parameters(params ReadOnlySpan<(string Name, object? Value)> values)
    {
        var parameters = new Dictionary<string, object?>(values.Length, StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            parameters[name] = value;
        }

        return parameters;
    }

    public static void ApplyFrameProtection(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XFrameOptions = "DENY";
        context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    }

    public static string Signals(IReadOnlyDictionary<string, object?> values) =>
        JsonSerializer.Serialize(values, DashboardJson.Options);
}
