using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public readonly record struct ConsoleRevealed(SecretReveal Reveal, string? ResetFormId, string Tone, string Message, string Title);

public readonly record struct ConsoleApplied(string? ResetFormId, string Tone, string Message, string Title);

public readonly record struct ConsoleInvalid(string Title, string Message);

public readonly record struct ConsoleApiFailed(ApiFailure Failure);

public readonly record struct ConsoleRedirected(string Url);

public readonly union ConsoleCommandOutcome(ConsoleRevealed, ConsoleApplied, ConsoleInvalid, ConsoleApiFailed, ConsoleRedirected);

public abstract class ConsoleCommandEndpoint(DashboardTabScopes scopes) : WorkspaceActionEndpoint(scopes)
{
    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var outcome = await CommandAsync(scope, projectId, form, cancellationToken);
        return outcome switch
        {
            ConsoleRevealed revealed => Applied(scope, view, revealed.Reveal, revealed.ResetFormId, revealed.Tone, revealed.Message, revealed.Title),
            ConsoleApplied applied => Applied(scope, view, null, applied.ResetFormId, applied.Tone, applied.Message, applied.Title),
            ConsoleInvalid invalid => DashboardResponses.Toast(DashboardTones.Warn, invalid.Message, invalid.Title),
            ConsoleApiFailed failed => DashboardErrorMapper.Toast(failed.Failure),
            ConsoleRedirected redirected => DatastarResults.Redirect(redirected.Url),
        };
    }

    protected abstract ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken);

    protected abstract ValueTask RenderTabAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        CancellationToken cancellationToken);

    private DatastarResponse Applied(
        DashboardTabScope scope,
        WorkspaceView view,
        SecretReveal? reveal,
        string? resetFormId,
        string tone,
        string message,
        string title)
    {
        var refresh = ConsoleActions.WantsRefresh(HttpContext);
        return DatastarResults.Stream(async (writer, cancellationToken) =>
        {
            if (refresh)
            {
                await RenderTabAsync(writer, scope, view, cancellationToken);
            }

            if (reveal is not null)
            {
                await reveal.PatchAsync(writer, cancellationToken);
            }

            if (resetFormId is { Length: > 0 })
            {
                await DashboardResponses.ResetFormAsync(writer, resetFormId, cancellationToken);
            }

            await DashboardResponses.PatchToastAsync(writer, tone, message, title, cancellationToken);
        });
    }
}
