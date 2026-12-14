using System.Globalization;
using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public readonly record struct SchemaDraftUpdated(SchemaDraftView Draft);

public readonly record struct SchemaVersionPublished(SchemaTemplateInfo Info);

public readonly record struct SchemaDraftRejected(SchemaDraftView Draft, DashboardError Error);

public readonly union SchemaDraftOutcome(SchemaDraftUpdated, SchemaVersionPublished, SchemaDraftRejected);

public sealed record SchemaRolloutInput(string Template, int Version, IReadOnlyList<string> Databases, bool Preview);

public readonly union SchemaRolloutInputOutcome(SchemaRolloutInput, SchemaInputInvalid);

public static class SchemaVersionsActions
{
    public const string PreviewOp = "preview";
    public const string ApplyOp = "apply";
    public const string RetryOp = "retry";
    public const string DatabasesField = "databases";
    public const string ConfirmField = "confirm";

    public static async Task<SchemaDraftOutcome> DraftAsync(
        TerraScaleClient sdk,
        string projectId,
        DashboardForm form,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(form);
        var op = form[SchemaDraftForm.Op];
        var revision = Math.Clamp(int.TryParse(form[SchemaDraftForm.Revision], NumberStyles.None, CultureInfo.InvariantCulture, out var rev) ? rev : 0, 0, int.MaxValue - 1) + 1;
        var source = form[SchemaDraftForm.Source] is { Length: > 0 and <= 120 } label ? label : "Draft";
        var edit = SchemaDraftForm.Read(form, SchemaDraftRules.Blank());
        if (op == SchemaDraftForm.ApplyJson)
        {
            return SchemaDraftRules.FromJson(form.Raw(SchemaDraftForm.JsonText)) switch
            {
                SchemaTemplateRequest imported => Updated(imported, 0, revision, "Imported JSON", $"Loaded {imported.Name} v{imported.Version} with {imported.Collections.Count} collection(s).", jsonMode: true),
                SchemaInputInvalid invalid => new SchemaDraftRejected(
                    SchemaVersionsLoader.DraftView(edit.Template, edit.Active, revision, source, null, invalid.Message, jsonMode: true),
                    new DashboardError("Check the JSON", invalid.Message, StatusCodes.Status400BadRequest, DashboardTones.Warn, "validation_error")),
            };
        }

        if (op == SchemaDraftForm.LoadPreset)
        {
            return SchemaVersionPresets.Create(form[SchemaDraftForm.Preset]) is { } preset
                ? Updated(preset, 0, revision, $"Preset {preset.Name}", $"Loaded the {preset.Name} preset.")
                : Updated(edit.Template, edit.Active, revision, source, "Choose a preset first.");
        }

        if (op == SchemaDraftForm.Generate)
        {
            var database = form[SchemaDraftForm.FromDatabase];
            if (!SchemaDraftRules.IsName(database))
            {
                return Updated(edit.Template, edit.Active, revision, source, "Enter the name of a database in this project.");
            }

            var failures = new List<ApiFailure>();
            var (captured, capturedFrom) = await SchemaVersionsLoader.CaptureAsync(sdk, projectId, database, edit.Template.Name, edit.Template.Version, failures, ct);
            return failures.Count > 0
                ? new SchemaDraftRejected(SchemaVersionsLoader.DraftView(edit.Template, edit.Active, revision, source), DashboardErrorMapper.Map(failures[0]))
                : Updated(captured, 0, revision, capturedFrom, $"{capturedFrom}: {captured.Collections.Count} collection(s).");
        }

        if (op == SchemaDraftForm.Blank)
        {
            return Updated(SchemaDraftRules.Blank(edit.Template.Name, edit.Template.Version), 0, revision, "New template", "Started a blank template.");
        }

        if (op == SchemaDraftForm.Publish)
        {
            return await PublishAsync(sdk.Tenancy(projectId), edit, revision, source, ct);
        }

        var applied = SchemaDraftForm.Apply(edit, op);
        return Updated(applied.Template, applied.Active, revision, source, applied.Notice);
    }

    public static SchemaRolloutInputOutcome ReadRollout(DashboardForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        var op = form[SchemaDraftForm.Op];
        if (op is not (PreviewOp or ApplyOp or RetryOp))
        {
            return new SchemaInputInvalid("Choose preview or apply.");
        }

        if (!SchemaDraftRules.IsName(form[SchemaVersionsRoutes.NameField]) || SchemaVersionsRoutes.Version(form[SchemaVersionsRoutes.VersionField]) is not { } version)
        {
            return new SchemaInputInvalid("Choose a published version first.");
        }

        var databases = form.All(DatabasesField).Distinct(StringComparer.Ordinal).ToArray();
        if (databases.Length is 0 or > SchemaVersionsRoutes.MaxRolloutDatabases)
        {
            return new SchemaInputInvalid($"Select 1 to {SchemaVersionsRoutes.MaxRolloutDatabases} databases.");
        }

        if (databases.Any(static name => !SchemaDraftRules.IsName(name)))
        {
            return new SchemaInputInvalid("One of the selected database names is invalid. Search again and reselect.");
        }

        if (op is ApplyOp or RetryOp && form[ConfirmField] != "true")
        {
            return new SchemaInputInvalid("Confirm that you reviewed the preview before applying.");
        }

        return new SchemaRolloutInput(form[SchemaVersionsRoutes.NameField], version, databases, op == PreviewOp);
    }

    public static async Task<SchemaRolloutView> RolloutAsync(
        TenancyClient tenancy,
        SchemaRolloutInput input,
        TimeProvider time,
        Func<SchemaRolloutView, ValueTask> progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenancy);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(progress);
        var view = new SchemaRolloutView(input.Template, input.Version, input.Preview, input.Databases, [], true, time.GetUtcNow(), null);
        var chunk = input.Preview ? SchemaVersionsRoutes.MaxRolloutDatabases : SchemaVersionsRoutes.RolloutChunk;
        var items = new List<SchemaRolloutItem>(input.Databases.Count);
        foreach (var batch in input.Databases.Chunk(chunk))
        {
            await progress(view with { Items = [.. items] });
            var request = new SchemaRolloutRequest(input.Template, input.Version, batch, input.Preview);
            var outcome = await tenancy.RolloutSchemaAsync(request, ct);
            items.AddRange(outcome switch
            {
                SchemaRolloutResult result => Complete(batch, result.Items),
                ApiFailure failure => batch.Select(name => new SchemaRolloutItem(name, SchemaRolloutStateNames.Failed, [], FailureMessage(failure, input.Preview))),
            });
        }

        return view with { Items = items, Running = false, FinishedAt = time.GetUtcNow() };
    }

    public static string Summary(SchemaRolloutView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var parts = SchemaRolloutStateNames.Ordered
            .Select(state => (State: state, Count: view.Count(state)))
            .Where(static pair => pair.Count > 0)
            .Select(static pair => $"{pair.Count} {SchemaRolloutStateNames.Label(pair.State).ToLowerInvariant()}");
        return string.Join(" · ", parts);
    }

    private static IEnumerable<SchemaRolloutItem> Complete(string[] batch, IReadOnlyList<SchemaRolloutItem> items)
    {
        var byName = items.GroupBy(static item => item.Database, StringComparer.Ordinal).ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        return batch.Select(name => byName.TryGetValue(name, out var item)
            ? item
            : new SchemaRolloutItem(name, SchemaRolloutStateNames.Failed, [], "The rollout returned no result for this database. Retry it."));
    }

    private static string FailureMessage(ApiFailure failure, bool preview)
    {
        if (failure.OutcomeUnknown && !preview)
        {
            return "The request may have run. Retry it; databases that already applied are skipped.";
        }

        return failure.Code switch
        {
            "schema_template_not_found" => "This version is not published. Publish it first.",
            "feature_disabled" => "Schema templates are disabled for this account.",
            string => failure.Message,
        };
    }

    private static async Task<SchemaDraftOutcome> PublishAsync(TenancyClient tenancy, SchemaDraftEdit edit, int revision, string source, CancellationToken ct)
    {
        var template = SchemaDraftRules.Normalize(edit.Template);
        var issues = SchemaDraftRules.Check(template);
        if (issues.Count > 0)
        {
            return new SchemaDraftRejected(
                SchemaVersionsLoader.DraftView(template, edit.Active, revision, source),
                new DashboardError("Fix the checks first", issues[0], StatusCodes.Status400BadRequest, DashboardTones.Warn, "validation_error"));
        }

        return await tenancy.CreateSchemaTemplateAsync(template, ct) switch
        {
            SchemaTemplateInfo info => new SchemaVersionPublished(info),
            ApiFailure failure => new SchemaDraftRejected(SchemaVersionsLoader.DraftView(template, edit.Active, revision, source), PublishError(failure)),
        };
    }

    private static DashboardError PublishError(ApiFailure failure) =>
        failure.Code switch
        {
            "schema_template_immutable" => new DashboardError(
                "Version already published",
                "This version exists with different collections. Published versions never change, so raise the version and publish again.",
                StatusCodes.Status409Conflict,
                DashboardTones.Warn,
                failure.Code),
            string => DashboardErrorMapper.Map(failure),
        };

    private static SchemaDraftUpdated Updated(SchemaTemplateRequest template, int active, int revision, string source, string? notice, bool jsonMode = false) =>
        new(SchemaVersionsLoader.DraftView(SchemaDraftRules.Normalize(template), active, revision, source, notice, null, jsonMode));
}
