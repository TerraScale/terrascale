using System.Text.Json;
using Microsoft.AspNetCore.Components;
using TerraScale.Dashboard.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public static class DashboardResponses
{
    public static DatastarResponse Toast(string tone, string message, string? title = null) =>
        DatastarResults.Stream((writer, cancellationToken) => PatchToastAsync(writer, tone, message, title, cancellationToken));

    public static DatastarResponse ClearToast() =>
        DatastarResults.Patch<Toast>(Parameters((nameof(Components.Toast.Message), string.Empty)), DashboardTabs.ToastSelector);

    public static DatastarResponse SignInRedirect(string returnPath) => DatastarResults.Redirect(DashboardUrls.LoginFor(returnPath));

    public static DatastarResponse Unavailable(DashboardUnavailable unavailable) => DashboardErrorMapper.Toast(unavailable.Failure);

    public static DatastarResponse FromSession(DashboardSessionOutcome outcome, string returnPath, Func<DashboardUser, DatastarResponse> onUser)
    {
        ArgumentNullException.ThrowIfNull(onUser);
        return outcome switch
        {
            DashboardUser user => onUser(user),
            DashboardAnonymous => SignInRedirect(returnPath),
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
        $"(navigator.clipboard ? navigator.clipboard.writeText(({sourceExpression}).textContent.trim()) : Promise.reject(new Error('clipboard unavailable')))"
        + $".then(() => {{ el.textContent = 'Copied'; setTimeout(() => el.textContent = {DashboardJson.JsString(label)}, 1800); }})"
        + $".catch(() => {{ el.textContent = 'Copy failed'; setTimeout(() => el.textContent = {DashboardJson.JsString(label)}, 2400); }})";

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

    public static string Signals(IReadOnlyDictionary<string, object?> values) =>
        JsonSerializer.Serialize(values, DashboardJson.Options);
}
