using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Databases.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

internal static class SchemaVersionsRenderer
{
    public static ValueTask PatchAsync(DatastarWriter writer, SchemaVersionsModel model, CancellationToken ct) =>
        writer.PatchComponentAsync<SchemaVersionsPanel>(
            DashboardResponses.Parameters((nameof(SchemaVersionsPanel.Model), model)),
            SchemaVersionsRoutes.PanelSelector,
            DatastarPatchMode.Outer,
            ct);
}

public sealed class SchemaVersionDraftEndpoint(DashboardTabScopes scopes) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesRoutes.Key;

    protected override string ActionPath => SchemaVersionsRoutes.DraftAction;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(view);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var state = SchemaVersionsState.From(view) with { Section = SchemaVersionsRoutes.AuthorSection };
        var outcome = await SchemaVersionsActions.DraftAsync(scope.Client, projectId, form, cancellationToken);
        return outcome switch
        {
            SchemaDraftUpdated updated => DatastarResults.Stream(async (writer, ct) =>
            {
                var model = await SchemaVersionsLoader.LoadAsync(scope.Client, projectId, state, updated.Draft, ct);
                await SchemaVersionsRenderer.PatchAsync(writer, model, ct);
                if (updated.Draft.Notice is { Length: > 0 } notice)
                {
                    await DashboardResponses.PatchToastAsync(writer, DashboardTones.Info, notice, "Draft updated", ct);
                }
            }),
            SchemaVersionPublished published => DatastarResults.Stream(async (writer, ct) =>
            {
                var next = state.ToVersion(published.Info.Name, published.Info.Version) with { Section = SchemaVersionsRoutes.VersionsSection, Page = string.Empty, Base = string.Empty };
                var model = await SchemaVersionsLoader.LoadAsync(scope.Client, projectId, next, null, ct);
                await SchemaVersionsRenderer.PatchAsync(writer, model, ct);
                await DashboardResponses.ReplaceUrlAsync(writer, next.Url(projectId), ct);
                await DashboardResponses.PatchToastAsync(
                    writer,
                    DashboardTones.Ok,
                    $"{published.Info.Name} v{published.Info.Version} is published and can no longer change. Preview it on a few databases next.",
                    "Version published",
                    ct);
            }),
            SchemaDraftRejected rejected => DatastarResults.Stream(async (writer, ct) =>
            {
                var model = await SchemaVersionsLoader.LoadAsync(scope.Client, projectId, state, rejected.Draft, ct);
                await SchemaVersionsRenderer.PatchAsync(writer, model, ct);
                await DashboardResponses.PatchToastAsync(writer, rejected.Error.Tone, rejected.Error.Message, rejected.Error.Title, ct);
            }),
        };
    }
}

public sealed class SchemaVersionRolloutEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesRoutes.Key;

    protected override string ActionPath => SchemaVersionsRoutes.RolloutAction;

    protected override ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(view);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return ValueTask.FromResult(NeedProject());
        }

        return ValueTask.FromResult(SchemaVersionsActions.ReadRollout(form) switch
        {
            SchemaInputInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
            SchemaRolloutInput input => DatastarResults.Stream((writer, ct) => RunAsync(writer, scope.Client, projectId, view, input, ct)),
        });
    }

    private async ValueTask RunAsync(DatastarWriter writer, TerraScaleClient sdk, string projectId, WorkspaceView view, SchemaRolloutInput input, CancellationToken ct)
    {
        var state = SchemaVersionsState.From(view).ToVersion(input.Template, input.Version) with { Section = SchemaVersionsRoutes.RolloutSection };
        var model = await SchemaVersionsLoader.LoadAsync(sdk, projectId, state, null, ct);
        var result = await SchemaVersionsActions.RolloutAsync(
            sdk.Tenancy(projectId),
            input,
            timeProvider,
            progress => SchemaVersionsRenderer.PatchAsync(writer, model with { Rollout = progress }, ct),
            ct);
        var refreshed = input.Preview ? model : await SchemaVersionsLoader.LoadAsync(sdk, projectId, state, null, ct);
        await SchemaVersionsRenderer.PatchAsync(writer, refreshed with { Rollout = result }, ct);
        var tone = result.Count(SchemaRolloutStateNames.Failed) > 0 ? DashboardTones.Danger
            : result.Count(SchemaRolloutStateNames.Blocked) > 0 ? DashboardTones.Warn
            : DashboardTones.Ok;
        var title = input.Preview ? "Preview ready" : "Rollout finished";
        await DashboardResponses.PatchToastAsync(writer, tone, SchemaVersionsActions.Summary(result), title, ct);
    }
}
