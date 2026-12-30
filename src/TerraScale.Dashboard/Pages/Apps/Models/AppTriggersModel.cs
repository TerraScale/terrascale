using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppDeadMessageView(
    string Id,
    int Attempts,
    int MaxAttempts,
    DateTimeOffset? FailedAt,
    string? Reason,
    string? LastError,
    string? TenantId,
    string? TenantLabel,
    int SizeBytes,
    string? Payload,
    bool PayloadTruncated);

public sealed record AppDeadMessagePageView(
    string Queue,
    IReadOnlyList<AppDeadMessageView> Items,
    string? NextCursor,
    DashboardError? Error = null);

public sealed record AppTriggersViewModelData(
    string ProjectId,
    string AppName,
    string? ActiveVersion,
    string PageUrl,
    DateTimeOffset Now,
    bool CanManage,
    IReadOnlyList<AppCronTriggerInfo> Crons,
    IReadOnlyList<AppQueueTriggerInfo> Queues,
    IReadOnlyList<AppJobSummary> Jobs,
    string? JobStateFilter,
    string? JobsCursor,
    string? JobsNextCursor,
    string? SelectedQueue = null,
    string? DeadCursor = null,
    string? SelectedPayloadId = null,
    AppDeadMessagePageView? DeadMessages = null,
    DashboardError? Error = null,
    DashboardError? JobsError = null,
    bool IsLoading = false)
{
    public const string SectionId = "app-triggers-section";
    public const string FragmentAction = "triggers-fragment";
    public const string RunCronAction = "crons-run";
    public const string RetryQueueMessageAction = "queues-retry";
    public const string RetryDeadBatchAction = "queues-dead-retry";
    public const string DeleteDeadBatchAction = "queues-dead-delete";
    public const string CancelJobAction = "jobs-cancel";
    public const int JobsPageSize = 25;
    public const int DeadPageSize = 25;

    public static readonly IReadOnlyList<(string Key, string Label)> JobStates =
    [
        ("", "All"),
        ("scheduled", "Scheduled"),
        ("running", "Running"),
        ("succeeded", "Succeeded"),
        ("failed", "Failed"),
        ("cancelled", "Cancelled"),
    ];

    public string RefreshUrl
    {
        get
        {
            var url = AppOperationsFormat.AppendQuery(
                DashboardTabs.ActionUrl(AppsRoutes.Tab, FragmentAction, ProjectId),
                AppsRoutes.AppQuery,
                AppName);
            if (JobStateFilter is { Length: > 0 } state)
            {
                url = AppOperationsFormat.AppendQuery(url, "state", state);
            }

            if (JobsCursor is { Length: > 0 } cursor)
            {
                url = AppOperationsFormat.AppendQuery(url, "cursor", cursor);
            }

            if (SelectedQueue is { Length: > 0 } queue)
            {
                url = AppOperationsFormat.AppendQuery(url, "queue", queue);
            }

            if (DeadCursor is { Length: > 0 } deadCursor)
            {
                url = AppOperationsFormat.AppendQuery(url, "deadCursor", deadCursor);
            }

            if (SelectedPayloadId is { Length: > 0 } payloadId)
            {
                url = AppOperationsFormat.AppendQuery(url, "payload", payloadId);
            }

            return url;
        }
    }

    public string RunCronUrl => SectionActionUrl(RunCronAction);

    public string RetryQueueMessageUrl => SectionActionUrl(RetryQueueMessageAction);

    public string RetryDeadBatchUrl => SectionActionUrl(RetryDeadBatchAction);

    public string DeleteDeadBatchUrl => SectionActionUrl(DeleteDeadBatchAction);

    public string CancelJobUrl => SectionActionUrl(CancelJobAction);

    private string SectionActionUrl(string action)
    {
        var url = AppOperationsFormat.AppendQuery(DashboardTabs.ActionUrl(AppsRoutes.Tab, action, ProjectId), AppsRoutes.AppQuery, AppName);
        return AppOperationsFormat.AppendQuery(url, AppsRoutes.SectionQuery, AppsRoutes.SectionKey(AppSection.Triggers));
    }

    public string JobsPageUrl(string? state, string? cursor = null)
    {
        var url = PageUrl;
        if (state is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "state", state);
        }

        if (cursor is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "cursor", cursor);
        }

        if (SelectedQueue is { Length: > 0 } queue)
        {
            url = AppOperationsFormat.AppendQuery(url, "queue", queue);
        }

        return url;
    }

    public string JobsFragmentUrl(string? state, string? cursor = null)
    {
        var url = AppOperationsFormat.AppendQuery(
            DashboardTabs.ActionUrl(AppsRoutes.Tab, FragmentAction, ProjectId),
            AppsRoutes.AppQuery,
            AppName);
        if (state is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "state", state);
        }

        if (cursor is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "cursor", cursor);
        }

        if (SelectedQueue is { Length: > 0 } queue)
        {
            url = AppOperationsFormat.AppendQuery(url, "queue", queue);
        }

        return url;
    }

    public string DeadQueuePageUrl(string? queue, string? cursor = null, string? payloadId = null)
    {
        var url = PageUrl;
        if (JobStateFilter is { Length: > 0 } state)
        {
            url = AppOperationsFormat.AppendQuery(url, "state", state);
        }

        if (queue is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "queue", queue);
        }

        if (cursor is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "deadCursor", cursor);
        }

        if (payloadId is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "payload", payloadId);
        }

        return url;
    }

    public string DeadQueueFragmentUrl(string? queue, string? cursor = null, string? payloadId = null)
    {
        var url = AppOperationsFormat.AppendQuery(
            DashboardTabs.ActionUrl(AppsRoutes.Tab, FragmentAction, ProjectId),
            AppsRoutes.AppQuery,
            AppName);
        if (JobStateFilter is { Length: > 0 } state)
        {
            url = AppOperationsFormat.AppendQuery(url, "state", state);
        }

        if (queue is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "queue", queue);
        }

        if (cursor is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "deadCursor", cursor);
        }

        if (payloadId is { Length: > 0 })
        {
            url = AppOperationsFormat.AppendQuery(url, "payload", payloadId);
        }

        return url;
    }

    public static string DeadReasonLabel(string? reason) => reason switch
    {
        "max_attempts" => "Max attempts reached",
        "rejected" => "Rejected by handler",
        null or "" => "Failed",
        _ => reason,
    };

    public static (string Label, string Tone) CronRunBadge(string state) => state switch
    {
        "succeeded" => ("Succeeded", DashboardTones.Ok),
        "running" => ("Running", DashboardTones.Info),
        "failed" => ("Failed", DashboardTones.Danger),
        _ => (state, DashboardTones.Muted),
    };

    public static (string Label, string Tone) JobStateBadge(string state) => state switch
    {
        "succeeded" => ("Succeeded", DashboardTones.Ok),
        "running" => ("Running", DashboardTones.Info),
        "scheduled" => ("Scheduled", DashboardTones.Muted),
        "failed" => ("Failed", DashboardTones.Danger),
        "cancelled" => ("Cancelled", DashboardTones.Warn),
        _ => (state, DashboardTones.Muted),
    };

    public static bool CanCancel(AppJobSummary job) =>
        job.State is "scheduled" or "running";

    public string ConfirmRunCron(AppCronTriggerInfo cron)
    {
        ArgumentNullException.ThrowIfNull(cron);
        return ConsoleActions.ConfirmSubmit(
            RunCronUrl,
            $"Run '{cron.Name}' on {AppName} right now, outside its normal schedule. If the scheduled run also fires soon, work can run twice.",
            "Run this cron now?",
            "Run now",
            danger: false,
            target: cron.Name,
            targetKind: "Cron",
            busyLabel: "Running cron…");
    }

    public string ConfirmCancelJob(AppJobSummary job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return ConsoleActions.ConfirmSubmit(
            CancelJobUrl,
            $"Stop job {AppOperationsFormat.ShortDigest(job.Id)} on {AppName}. If a worker already started it, the current attempt may finish before cancellation takes effect.",
            "Cancel this job?",
            "Cancel job",
            danger: true,
            target: AppOperationsFormat.ShortDigest(job.Id),
            targetKind: "Job",
            busyLabel: "Cancelling job…");
    }
}
