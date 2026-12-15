using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public readonly record struct SchemaJobStart(SchemaRolloutJobRequest Request);

public readonly record struct SchemaJobControl(string Id, string Action);

public readonly record struct SchemaJobWatch;

public readonly union SchemaJobInput(SchemaJobStart, SchemaJobControl, SchemaJobWatch, SchemaInputInvalid);

public readonly record struct SchemaJobChanged(SchemaRolloutJob Job);

public readonly record struct SchemaJobRejected(DashboardError Error);

public readonly union SchemaJobOutcome(SchemaJobChanged, SchemaJobRejected);

public static class SchemaVersionJobsActions
{
    public const string PreviewOp = "job-preview";
    public const string ApplyOp = "job-apply";
    public const string PauseOp = "pause";
    public const string ResumeOp = "resume";
    public const string RetryOp = "retry";
    public const string WatchOp = "watch";
    public const string JobIdField = "job";
    public const string ConfirmField = "confirm";

    public static readonly TimeSpan WatchDelay = TimeSpan.FromSeconds(4);

    public static SchemaJobInput Read(DashboardForm form, SchemaVersionsState state)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(state);
        var op = form[SchemaDraftForm.Op];
        if (op == WatchOp)
        {
            return new SchemaJobWatch();
        }

        if (op is PauseOp or ResumeOp or RetryOp)
        {
            return form[JobIdField] is { Length: > 0 and <= 120 } id
                ? new SchemaJobControl(id, op)
                : new SchemaInputInvalid("This job is no longer listed. Refresh the job history.");
        }

        if (op is not (PreviewOp or ApplyOp))
        {
            return new SchemaInputInvalid("Choose preview or apply.");
        }

        if (!SchemaDraftRules.IsName(state.Name) || state.Version is not { } version)
        {
            return new SchemaInputInvalid("Choose a published version first.");
        }

        if (state.SelectorFrom is { } from && from >= version)
        {
            return new SchemaInputInvalid($"Only upgrades run. Pick a current version below v{version}, or leave it empty.");
        }

        if (op == ApplyOp && form[ConfirmField] != "true")
        {
            return new SchemaInputInvalid("Confirm that you reviewed the preview job before applying.");
        }

        return new SchemaJobStart(SchemaVersionJobsLoader.Request(state, state.Name, version, op == PreviewOp));
    }

    public static async Task<SchemaJobOutcome> RunAsync(TenancyClient tenancy, SchemaJobInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenancy);
        return input switch
        {
            SchemaJobStart start => await tenancy.CreateSchemaRolloutJobAsync(start.Request, ct) switch
            {
                SchemaRolloutJob job => new SchemaJobChanged(job),
                ApiFailure failure => new SchemaJobRejected(Error(failure)),
            },
            SchemaJobControl control => await tenancy.ControlSchemaRolloutJobAsync(control.Id, control.Action, ct) switch
            {
                SchemaRolloutJob job => new SchemaJobChanged(job),
                ApiFailure failure => new SchemaJobRejected(Error(failure)),
            },
            SchemaJobWatch => new SchemaJobRejected(Invalid("Nothing to run.")),
            SchemaInputInvalid invalid => new SchemaJobRejected(Invalid(invalid.Message)),
        };
    }

    public static string Toast(SchemaRolloutJob job, string op)
    {
        ArgumentNullException.ThrowIfNull(job);
        var target = SchemaJobText.Target(job.Selector);
        return op switch
        {
            PreviewOp => $"Previewing {target} on every matching database. Nothing is written.",
            ApplyOp => $"Applying {target} in the background. You can pause it at any time.",
            PauseOp => $"Paused {target}. Databases already applied keep the new version.",
            ResumeOp => $"Resumed {target}.",
            RetryOp => $"Retrying {DashboardFormat.Count(job.Failed)} failed databases for {target}.",
            string => target,
        };
    }

    private static DashboardError Error(ApiFailure failure) =>
        failure.Code switch
        {
            "schema_template_not_found" => new DashboardError("Version not published", "Publish this version before you roll it out.", StatusCodes.Status404NotFound, DashboardTones.Warn, failure.Code),
            "schema_rollout_job_not_found" => new DashboardError("Job not found", "This rollout job no longer exists. Refresh the job history.", StatusCodes.Status404NotFound, DashboardTones.Warn, failure.Code),
            "feature_disabled" => new DashboardError("Schema templates are off", "Schema templates are disabled for this account.", StatusCodes.Status403Forbidden, DashboardTones.Warn, failure.Code),
            string => DashboardErrorMapper.Map(failure),
        };

    private static DashboardError Invalid(string message) =>
        new("Check the job", message, StatusCodes.Status400BadRequest, DashboardTones.Warn, "validation_error");
}
