using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Databases.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

public sealed class SchemaVersionJobsEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesRoutes.Key;

    protected override string ActionPath => SchemaVersionsRoutes.JobsAction;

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

        var state = SchemaVersionsState.From(view) with { Section = SchemaVersionsRoutes.JobsSection };
        var op = form[SchemaDraftForm.Op];
        return ValueTask.FromResult(SchemaVersionJobsActions.Read(form, state) switch
        {
            SchemaInputInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
            SchemaJobWatch => DatastarResults.Stream((writer, ct) => WatchAsync(writer, scope.Client, projectId, state, ct)),
            SchemaJobStart start => DatastarResults.Stream((writer, ct) => ChangeAsync(writer, scope.Client, projectId, state, start, op, ct)),
            SchemaJobControl control => DatastarResults.Stream((writer, ct) => ChangeAsync(writer, scope.Client, projectId, state, control, op, ct)),
        });
    }

    private static async ValueTask ChangeAsync(
        DatastarWriter writer,
        TerraScaleClient sdk,
        string projectId,
        SchemaVersionsState state,
        SchemaJobInput input,
        string op,
        CancellationToken ct)
    {
        var outcome = await SchemaVersionJobsActions.RunAsync(sdk.Tenancy(projectId), input, ct);
        var next = outcome switch
        {
            SchemaJobChanged changed when op is SchemaVersionJobsActions.PreviewOp or SchemaVersionJobsActions.ApplyOp => state with { Job = changed.Job.Id, JobCursor = string.Empty },
            SchemaJobChanged changed => state with { Job = changed.Job.Id },
            SchemaJobRejected => state,
        };
        var model = await SchemaVersionsLoader.LoadAsync(sdk, projectId, next, null, ct);
        await SchemaVersionsRenderer.PatchAsync(writer, model, ct);
        await DashboardResponses.ReplaceUrlAsync(writer, next.Url(projectId), ct);
        await (outcome switch
        {
            SchemaJobChanged changed => DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, SchemaVersionJobsActions.Toast(changed.Job, op), "Rollout job updated", ct),
            SchemaJobRejected rejected => DashboardResponses.PatchToastAsync(writer, rejected.Error.Tone, rejected.Error.Message, rejected.Error.Title, ct),
        });
    }

    private async ValueTask WatchAsync(DatastarWriter writer, TerraScaleClient sdk, string projectId, SchemaVersionsState state, CancellationToken ct)
    {
        await Task.Delay(SchemaVersionJobsActions.WatchDelay, timeProvider, ct);
        var (items, next, error) = await SchemaVersionJobsLoader.HistoryAsync(sdk.Tenancy(projectId), state.JobCursor, ct);
        var model = new SchemaVersionsModel(projectId, state, [], null, null, null, null, null, [], null, null, new SchemaJobsView(items, next, null, error));
        await writer.PatchComponentAsync<SchemaVersionJobList>(
            DashboardResponses.Parameters((nameof(SchemaVersionJobList.Model), model)),
            SchemaVersionJobList.Selector,
            DatastarPatchMode.Outer,
            ct);
    }
}
