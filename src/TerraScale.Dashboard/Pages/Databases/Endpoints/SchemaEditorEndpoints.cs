using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Databases.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Databases.Endpoints;

internal static class SchemaEditorRenderer
{
    public static ValueTask PatchAsync(DatastarWriter writer, SchemaEditorContext context, SchemaEditorState? state, CancellationToken ct) =>
        writer.PatchComponentAsync<SchemaEditor>(
            DashboardResponses.Parameters((nameof(SchemaEditor.Context), context), (nameof(SchemaEditor.State), state)),
            $"#{SchemaEditorContext.ElementId}",
            DatastarPatchMode.Outer,
            ct);

    public static ValueTask<SchemaEditorContext> LoadAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken ct) =>
        SchemaEditorLoader.LoadAsync(scope.Client, scope.User.Id, projectId, form[DatabasesRoutes.DatabaseField], form[DatabasesRoutes.TenantField], form[SchemaEditForm.CollectionKey], ct);

    public static SchemaEdit ReadEdit(DashboardForm form, CollectionDefinition saved, string op)
    {
        if (op == SchemaEditForm.Restore)
        {
            return SchemaEdit.FromJson(form.Raw(SchemaEditForm.RestoreKey), saved.Name) is { } restored
                ? SchemaEditMerge.Rebase(restored, saved) with { Restored = "Restored the changes you had not applied yet. Review them, or discard them to start from the saved schema." }
                : SchemaEdit.From(saved);
        }

        return SchemaEditMerge.Rebase(SchemaEditForm.Read(form, saved.Name), saved);
    }
}

public sealed class SchemaEditEndpoint(DashboardTabScopes scopes) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesRoutes.Key;

    protected override string ActionPath => SchemaEditorContext.EditAction;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(form);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var context = await SchemaEditorRenderer.LoadAsync(scope, projectId, form, cancellationToken);
        if (context.Selected is not { } saved)
        {
            return DatastarResults.Stream(async (writer, ct) =>
            {
                await SchemaEditorRenderer.PatchAsync(writer, context, null, ct);
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Warn, "This collection is no longer in the database. Your unapplied changes are still saved in this browser.", "Collection not found", ct);
            });
        }

        var op = form[SchemaEditForm.Op] is { Length: > 0 } requested ? requested : SchemaEditForm.Sync;
        var edit = SchemaEditForm.Apply(SchemaEditorRenderer.ReadEdit(form, saved, op), op, saved, form.Raw(SchemaEditForm.PasteKey));
        var state = SchemaEditorState.For(edit, saved, context.Collections) with { ReadOnly = context.ReadOnly };
        if (edit.Reviewing && state.Plan.Problems.Count > 0)
        {
            var count = state.Plan.Problems.Count;
            state = state with
            {
                Edit = edit with { Reviewing = false, Focus = state.Plan.Problems[0].Target, Notice = count == 1 ? "Fix the problem marked below, then review again." : $"Fix the {count} problems marked below, then review again." },
            };
        }
        else if (edit.Reviewing && !state.Plan.HasChanges)
        {
            state = state with { Edit = edit with { Reviewing = false, Notice = "There is nothing to apply. The editor matches the saved schema." } };
        }
        else if (edit.Reviewing)
        {
            var impact = await SchemaEditorActions.ImpactAsync(scope.Client, projectId, context.Database, saved.Name, state.Plan, cancellationToken);
            state = UniqueDefault(state, impact) is { } clash
                ? state with { Plan = state.Plan with { Problems = [clash] }, Edit = edit with { Reviewing = false, Focus = clash.Target, Notice = "Fix the problem marked below, then review again." } }
                : state with { Impact = impact, ReviewHash = state.Plan.Hash(SchemaEdit.Fingerprint(saved)), Edit = edit with { Focus = "schema-review" } };
        }

        return DatastarResults.Stream((writer, ct) => SchemaEditorRenderer.PatchAsync(writer, context, state, ct));
    }

    private static SchemaProblem? UniqueDefault(SchemaEditorState state, SchemaImpact impact)
    {
        if (impact.Documents is not > 1)
        {
            return null;
        }

        var change = state.Plan.Changes.FirstOrDefault(static item => item.Added is { Unique: true, DefaultValue.Length: > 0 } && item.Row.Length > 0);
        return change is null
            ? null
            : new SchemaProblem(
                change.Row + "d",
                $"All {SchemaEditText.Count(impact.Documents.Value)} existing documents would get this same default, so {change.Added!.Name} can't be unique. Clear the default and make it optional, or untick Unique.");
    }
}

public sealed class SchemaApplyEndpoint(DashboardTabScopes scopes) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesRoutes.Key;

    protected override string ActionPath => SchemaEditorContext.ApplyAction;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(form);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var context = await SchemaEditorRenderer.LoadAsync(scope, projectId, form, cancellationToken);
        if (context.Selected is not { } saved)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "This collection is no longer in the database, so nothing was applied.", "Collection not found");
        }

        if (context.ReadOnly)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Your role can read this schema but not change it. Ask a project admin for the Member role.", "Read-only");
        }

        var edit = SchemaEditMerge.Rebase(SchemaEditForm.Read(form, saved.Name), saved) with { Reviewing = true };
        var state = SchemaEditorState.For(edit, saved, context.Collections);
        var hash = state.Plan.Hash(SchemaEdit.Fingerprint(saved));
        if (state.Plan.Problems.Count > 0)
        {
            var blocked = state with { Edit = edit with { Reviewing = false, Focus = state.Plan.Problems[0].Target } };
            return DatastarResults.Stream(async (writer, ct) =>
            {
                await SchemaEditorRenderer.PatchAsync(writer, context, blocked, ct);
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Warn, "Nothing was applied. Fix the problem marked in the list, then review again.", "Review again", ct);
            });
        }

        if (!state.Plan.HasChanges)
        {
            var settled = SchemaEditorState.For(SchemaEdit.From(saved) with { Notice = $"Nothing was applied: {saved.Name} already matches these changes." }, saved, context.Collections) with { ReadOnly = context.ReadOnly };
            return DatastarResults.Stream((writer, ct) => SchemaEditorRenderer.PatchAsync(writer, context, settled, ct));
        }

        if (!string.Equals(form[SchemaEditForm.PlanKey], hash, StringComparison.Ordinal))
        {
            var impact = await SchemaEditorActions.ImpactAsync(scope.Client, projectId, context.Database, saved.Name, state.Plan, cancellationToken);
            var refreshed = state with { Impact = impact, ReviewHash = hash, Edit = edit with { Focus = "schema-review" } };
            return DatastarResults.Stream(async (writer, ct) =>
            {
                await SchemaEditorRenderer.PatchAsync(writer, context, refreshed, ct);
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Warn, "The schema changed after you opened the review, so nothing was applied. Check the updated list and apply again.", "Review again", ct);
            });
        }

        var impactBefore = await SchemaEditorActions.ImpactAsync(scope.Client, projectId, context.Database, saved.Name, state.Plan, cancellationToken);
        if (impactBefore.LosesData(state.Plan) && !string.Equals(form[SchemaEditForm.ConfirmKey], saved.Name, StringComparison.Ordinal))
        {
            var confirm = state with { Impact = impactBefore, ReviewHash = hash, Edit = edit with { Focus = "confirm" } };
            return DatastarResults.Stream(async (writer, ct) =>
            {
                await SchemaEditorRenderer.PatchAsync(writer, context, confirm, ct);
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Warn, $"These changes delete saved values. Type {saved.Name} in the confirmation box to apply them.", "Confirm first", ct);
            });
        }

        var running = state with { Impact = impactBefore, ReviewHash = hash };
        var gate = SchemaApplyGate.Key(projectId, context.Database, saved.Name);
        return DatastarResults.Stream(async (writer, ct) =>
        {
            if (!SchemaApplyGate.TryEnter(gate))
            {
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Warn, $"Changes to {saved.Name} are already being applied. Wait for them to finish, then check the list.", "Already applying", ct);
                return;
            }

            try
            {
                await RunAsync(writer, ct);
            }
            finally
            {
                SchemaApplyGate.Exit(gate);
            }
        });

        async Task RunAsync(DatastarWriter writer, CancellationToken ct)
        {
            var outcome = await SchemaEditorActions.ApplyAsync(
                scope.Client,
                projectId,
                context.Database,
                saved.Name,
                state.Plan,
                progress => SchemaEditorRenderer.PatchAsync(writer, context, running with { Progress = progress }, ct),
                ct);
            var fresh = await SchemaEditorLoader.LoadAsync(scope.Client, scope.User.Id, projectId, context.Database, context.Tenant ?? string.Empty, saved.Name, ct);
            switch (outcome)
            {
                case SchemaApplied applied:
                    var current = fresh.Selected ?? applied.Collection ?? saved;
                    var clean = SchemaEditorState.For(SchemaEdit.From(current) with { Focus = "applied" }, current, fresh.Collections) with
                    {
                        ReadOnly = fresh.ReadOnly,
                        Applied = applied.Changes == 1 ? $"Schema updated: 1 change applied to {saved.Name}." : $"Schema updated: {applied.Changes} changes applied to {saved.Name}.",
                    };
                    await SchemaEditorRenderer.PatchAsync(writer, fresh, clean, ct);
                    break;
                case SchemaApplyFailed failed:
                    var failedChange = state.Plan.Changes[failed.Change];
                    var latest = fresh.Selected ?? saved;
                    var remaining = SchemaEditorState.For(edit with { Reviewing = false, Base = SchemaEdit.Fingerprint(latest), BaseSchema = latest, Focus = failedChange.Row.Length > 0 ? failedChange.Row + "n" : string.Empty }, latest, fresh.Collections) with
                    {
                        Error = $"Schema change stopped. {failedChange.Title} failed: {failed.Message} Steps before it are saved; everything else is still here to fix and apply again.",
                        ErrorTarget = failedChange.Row,
                        ReadOnly = fresh.ReadOnly,
                    };
                    await SchemaEditorRenderer.PatchAsync(writer, fresh, remaining, ct);
                    break;
            }
        }
    }
}
