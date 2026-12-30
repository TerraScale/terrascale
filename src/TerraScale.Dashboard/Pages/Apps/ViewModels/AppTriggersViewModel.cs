using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.ViewModels;

internal static class AppTriggersViewModel
{
    internal static ValueTask<AppTriggersViewModelData> LoadForSectionAsync(
        AppSectionContext context,
        CancellationToken cancellationToken = default) =>
        LoadCoreAsync(
            context.Client,
            context.ProjectId,
            context.App.Name,
            context.CanManage,
            context.View["state"],
            context.View["cursor"],
            context.View["queue"],
            context.View["deadCursor"],
            context.View["payload"],
            context.Now,
            context.PageUrl,
            cancellationToken);

    internal static async ValueTask<AppTriggersViewModelData> LoadAsync(
        TerraScaleClient client,
        string projectId,
        ProjectInfo? initialProject,
        string appName,
        bool hostingEnabled,
        string? jobState = null,
        string? jobsCursor = null,
        string? selectedQueue = null,
        string? deadCursor = null,
        string? payloadId = null,
        TimeProvider? time = null,
        string? pageUrl = null,
        CancellationToken cancellationToken = default)
    {
        var clock = time ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        var cleanState = NormalizeState(jobState);
        var cleanCursor = string.IsNullOrWhiteSpace(jobsCursor) ? null : jobsCursor.Trim();
        var cleanQueue = string.IsNullOrWhiteSpace(selectedQueue) ? null : selectedQueue.Trim();
        var cleanDeadCursor = string.IsNullOrWhiteSpace(deadCursor) ? null : deadCursor.Trim();
        var resolvedPageUrl = pageUrl ?? DefaultPageUrl(projectId, appName);

        if (!hostingEnabled)
        {
            return new AppTriggersViewModelData(
                projectId,
                appName,
                null,
                resolvedPageUrl,
                now,
                false,
                [],
                [],
                [],
                cleanState,
                cleanCursor,
                null,
                cleanQueue,
                cleanDeadCursor,
                null,
                null,
                Error: DashboardErrorMapper.Map(new ServiceUnavailable("hosting_disabled", "App hosting is disabled.", null)));
        }

        ProjectInfo project;
        if (initialProject?.Id == projectId)
        {
            project = initialProject;
        }
        else
        {
            var projectOutcome = await client.Projects.GetProjectAsync(projectId, cancellationToken);
            if (projectOutcome is ApiFailure projectFailure)
            {
                return new AppTriggersViewModelData(
                    projectId,
                    appName,
                    null,
                    resolvedPageUrl,
                    now,
                    false,
                    [],
                    [],
                    [],
                    cleanState,
                    cleanCursor,
                    null,
                    cleanQueue,
                    cleanDeadCursor,
                    null,
                    null,
                    Error: DashboardErrorMapper.Map(projectFailure));
            }

            project = projectOutcome switch
            {
                ProjectInfo info => info,
                ApiFailure => default!,
            };
        }

        return await LoadCoreAsync(
            client,
            project.Id,
            appName,
            project.Role is ProjectRoles.Owner or ProjectRoles.Admin,
            cleanState,
            cleanCursor,
            cleanQueue,
            cleanDeadCursor,
            payloadId,
            now,
            resolvedPageUrl,
            cancellationToken);
    }

    private static async ValueTask<AppTriggersViewModelData> LoadCoreAsync(
        TerraScaleClient client,
        string projectId,
        string appName,
        bool canManage,
        string? jobState,
        string? jobsCursor,
        string? selectedQueue,
        string? deadCursor,
        string? payloadId,
        DateTimeOffset now,
        string resolvedPageUrl,
        CancellationToken cancellationToken)
    {
        var cleanState = NormalizeState(jobState);
        var cleanCursor = string.IsNullOrWhiteSpace(jobsCursor) ? null : jobsCursor.Trim();
        var cleanQueue = string.IsNullOrWhiteSpace(selectedQueue) ? null : selectedQueue.Trim();
        var cleanDeadCursor = string.IsNullOrWhiteSpace(deadCursor) ? null : deadCursor.Trim();
        var cleanPayloadId = string.IsNullOrWhiteSpace(payloadId) ? null : payloadId.Trim();

        var triggersTask = client.Apps.GetTriggersAsync(projectId, appName, cancellationToken);
        var jobsTask = client.Apps.ListJobsAsync(projectId, appName, cleanState, AppTriggersViewModelData.JobsPageSize, cleanCursor, cancellationToken);
        var deadTask = cleanQueue is not null
            ? client.Apps.ListDeadMessagesAsync(
                projectId,
                appName,
                cleanQueue,
                AppTriggersViewModelData.DeadPageSize,
                cleanDeadCursor,
                includePayload: canManage && cleanPayloadId is not null,
                cancellationToken)
            : null;
        var tenantsTask = cleanQueue is not null
            ? client.Tenancy(projectId).ListTenantsAsync(new TenantDirectoryQuery(Limit: 100), cancellationToken)
            : null;

        await Task.WhenAll(new Task?[] { triggersTask, jobsTask, deadTask, tenantsTask }.OfType<Task>());

        var triggersOutcome = await triggersTask;
        var (jobs, nextCursor, jobsError) = UnwrapJobs(await jobsTask);

        AppDeadMessagePageView? deadPage = null;
        if (cleanQueue is not null && deadTask is not null)
        {
            var tenantLabels = tenantsTask is not null ? BuildTenantLabels(UnwrapTenants(await tenantsTask)) : null;
            deadPage = BuildDeadPage(cleanQueue, await deadTask, cleanPayloadId, tenantLabels);
        }

        return triggersOutcome switch
        {
            AppTriggersResponse triggers => new AppTriggersViewModelData(
                projectId,
                appName,
                triggers.Version,
                resolvedPageUrl,
                now,
                canManage,
                triggers.Crons,
                triggers.Queues,
                jobs,
                cleanState,
                cleanCursor,
                nextCursor,
                cleanQueue,
                cleanDeadCursor,
                cleanPayloadId,
                deadPage,
                Error: null,
                JobsError: jobsError),
            ApiFailure failure => new AppTriggersViewModelData(
                projectId,
                appName,
                null,
                resolvedPageUrl,
                now,
                canManage,
                [],
                [],
                jobs,
                cleanState,
                cleanCursor,
                nextCursor,
                cleanQueue,
                cleanDeadCursor,
                cleanPayloadId,
                deadPage,
                Error: DashboardErrorMapper.Map(failure),
                JobsError: jobsError),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> RunCronAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var app = form["app"].Trim();
        var cron = form["cron"].Trim();
        if (app.Length == 0 || cron.Length == 0)
        {
            return new ConsoleInvalid("Missing cron", "Refresh Triggers and choose a cron schedule to run.");
        }

        return await client.Apps.RunCronAsync(projectId, app, cron, cancellationToken: cancellationToken) switch
        {
            RunAppCronResponse run when run.ErrorCode is { Length: > 0 } => new ConsoleApplied(
                null,
                DashboardTones.Warn,
                $"'{run.Name}' finished with an error after {run.DurationMs} ms (HTTP {run.Status}).",
                "Cron finished with error"),
            RunAppCronResponse run => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"'{run.Name}' finished in {run.DurationMs} ms (HTTP {run.Status}).",
                "Cron ran"),
            ApiFailure { Code: "cron_not_found" } => new ConsoleInvalid("Cron not found", "This cron is no longer in the active release. Refresh Triggers."),
            ApiFailure { Code: "tick_already_claimed" } => new ConsoleInvalid("Already running", "A run for this schedule slot is already recorded. Wait a moment and try again."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> RetryQueueMessageAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var app = form["app"].Trim();
        var queue = form["queue"].Trim();
        var messageId = form["messageId"].Trim();
        if (app.Length == 0 || queue.Length == 0)
        {
            return new ConsoleInvalid("Missing queue", "Refresh Triggers and try again.");
        }

        if (messageId.Length == 0)
        {
            return new ConsoleInvalid("Select a message", "Choose a failed message to retry.");
        }

        return await client.Apps.RetryQueueMessageAsync(projectId, app, queue, messageId, cancellationToken) switch
        {
            RetryAppQueueMessageResponse retried => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"Message {AppOperationsFormat.ShortDigest(retried.Id)} was moved back to waiting in queue '{retried.Queue}'.",
                "Message queued for retry"),
            ApiFailure { Code: "message_not_found" } => new ConsoleInvalid("Message not found", "Refresh the failed messages list and try again."),
            ApiFailure { Code: "queue_message_not_dead" } => new ConsoleInvalid("Message is not failed", "Only failed messages can be retried."),
            ApiFailure { Code: "queue_not_found" } => new ConsoleInvalid("Queue not found", "This queue is no longer in the active release. Refresh Triggers."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> RetryDeadBatchAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var app = form["app"].Trim();
        var queue = form["queue"].Trim();
        var ids = form.All("ids").Distinct(StringComparer.Ordinal).Take(100).ToArray();
        if (app.Length == 0 || queue.Length == 0)
        {
            return new ConsoleInvalid("Missing queue", "Refresh Triggers and select a queue.");
        }

        if (ids.Length == 0)
        {
            return new ConsoleInvalid("Select messages", "Check at least one failed message to retry.");
        }

        return UnwrapRetryDead(queue, await client.Apps.RetryDeadMessagesAsync(projectId, app, queue, ids, cancellationToken));
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeleteDeadBatchAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var app = form["app"].Trim();
        var queue = form["queue"].Trim();
        var ids = form.All("ids").Distinct(StringComparer.Ordinal).Take(100).ToArray();
        if (app.Length == 0 || queue.Length == 0)
        {
            return new ConsoleInvalid("Missing queue", "Refresh Triggers and select a queue.");
        }

        if (ids.Length == 0)
        {
            return new ConsoleInvalid("Select messages", "Check at least one failed message to remove.");
        }

        return UnwrapDeleteDead(queue, await client.Apps.DeleteDeadMessagesAsync(projectId, app, queue, ids, cancellationToken));
    }

    internal static async ValueTask<ConsoleCommandOutcome> CancelJobAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var app = form["app"].Trim();
        var jobId = form["jobId"].Trim();
        if (app.Length == 0 || jobId.Length == 0)
        {
            return new ConsoleInvalid("Missing job", "Refresh Triggers and choose a job to cancel.");
        }

        return await client.Apps.CancelJobAsync(projectId, app, jobId, cancellationToken) switch
        {
            CancelAppJobResponse { AlreadyCancelled: true } cancelled => new ConsoleApplied(
                null,
                DashboardTones.Info,
                $"Job {AppOperationsFormat.ShortDigest(cancelled.Id)} was already cancelled.",
                "Job already cancelled"),
            CancelAppJobResponse cancelled => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"Job {AppOperationsFormat.ShortDigest(cancelled.Id)} was cancelled.",
                "Job cancelled"),
            ApiFailure { Code: "job_not_found" } => new ConsoleInvalid("Job not found", "Refresh Triggers to see the latest job list."),
            ApiFailure { Code: "job_not_cancellable" } => new ConsoleInvalid("Cannot cancel job", "Only scheduled or running jobs can be cancelled."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static AppDeadMessagePageView BuildDeadPage(
        string queue,
        AppDeadMessageListOutcome outcome,
        string? selectedPayloadId,
        Dictionary<string, string>? tenantLabels) => outcome switch
    {
        AppDeadMessageListResponse response => new AppDeadMessagePageView(
            response.Queue,
            [.. response.Items.Select(item => new AppDeadMessageView(
                item.Id,
                item.Attempts,
                item.MaxAttempts,
                item.FailedAt,
                item.Reason,
                item.LastError,
                item.TenantId,
                item.TenantId is { Length: > 0 } tid && tenantLabels is not null && tenantLabels.TryGetValue(tid, out var label) ? label : null,
                item.SizeBytes,
                selectedPayloadId is not null && string.Equals(item.Id, selectedPayloadId, StringComparison.Ordinal) ? item.Payload : null,
                selectedPayloadId is not null && string.Equals(item.Id, selectedPayloadId, StringComparison.Ordinal) && item.PayloadTruncated == true))],
            response.NextCursor),
        ApiFailure failure => new AppDeadMessagePageView(queue, [], null, DashboardErrorMapper.Map(failure)),
    };

    private static ConsoleCommandOutcome UnwrapRetryDead(string queue, RetryAppDeadMessagesOutcome outcome) => outcome switch
    {
        RetryAppDeadMessagesResponse response => new ConsoleApplied(
            null,
            DashboardTones.Ok,
            response.Skipped.Count > 0
                ? $"{response.Retried.Count} {(response.Retried.Count == 1 ? "message" : "messages")} queued for retry in '{queue}'. {response.Skipped.Count} skipped."
                : $"{response.Retried.Count} {(response.Retried.Count == 1 ? "message" : "messages")} queued for retry in '{queue}'.",
            "Messages queued for retry"),
        ApiFailure { Code: "queue_not_found" } => new ConsoleInvalid("Queue not found", "This queue is no longer in the active release. Refresh Triggers."),
        ApiFailure failure => new ConsoleApiFailed(failure),
    };

    private static ConsoleCommandOutcome UnwrapDeleteDead(string queue, DeleteAppDeadMessagesOutcome outcome) => outcome switch
    {
        DeleteAppDeadMessagesResponse response => new ConsoleApplied(
            null,
            DashboardTones.Ok,
            response.Skipped.Count > 0
                ? $"{response.Deleted.Count} {(response.Deleted.Count == 1 ? "message" : "messages")} removed from '{queue}'. {response.Skipped.Count} skipped."
                : $"{response.Deleted.Count} {(response.Deleted.Count == 1 ? "message" : "messages")} removed from '{queue}'.",
            "Failed messages removed"),
        ApiFailure { Code: "queue_not_found" } => new ConsoleInvalid("Queue not found", "This queue is no longer in the active release. Refresh Triggers."),
        ApiFailure failure => new ConsoleApiFailed(failure),
    };

    private static IReadOnlyList<TenantInfo> UnwrapTenants(ListTenantsOutcome outcome) => outcome switch
    {
        TenantListResponse list => list.Items,
        ApiFailure => [],
    };

    private static Dictionary<string, string> BuildTenantLabels(IReadOnlyList<TenantInfo> tenants)
    {
        var map = new Dictionary<string, string>(tenants.Count, StringComparer.Ordinal);
        foreach (var tenant in tenants)
        {
            map[tenant.Id] = tenant.DisplayName.Length > 0 ? $"{tenant.DisplayName} ({tenant.ExternalId})" : tenant.ExternalId;
        }

        return map;
    }

    private static (IReadOnlyList<AppJobSummary> Items, string? NextCursor, DashboardError? Error) UnwrapJobs(AppJobListOutcome outcome) => outcome switch
    {
        AppJobListResponse page => (page.Items, page.NextCursor, null),
        ApiFailure failure => ([], null, DashboardErrorMapper.Map(failure)),
    };

    private static string? NormalizeState(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "scheduled" or "running" or "succeeded" or "failed" or "cancelled" => raw.Trim().ToLowerInvariant(),
        _ => null,
    };

    private static string DefaultPageUrl(string projectId, string appName) =>
        AppsRoutes.AppUrl(projectId, appName, AppSection.Triggers);
}
