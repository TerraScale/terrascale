using System.Buffers;
using System.Globalization;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Containers.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Containers.ViewModels;

internal static class ContainersViewModel
{
    private const string DisabledCode = "containers_disabled";
    private const string WrongRegionCode = "wrong_region";
    private const string UsageOffCode = "feature_unavailable";
    private const string OwnerSessionCode = "owner_session_required";

    private static readonly SearchValues<char> LowerHex = SearchValues.Create("0123456789abcdef");

    private static readonly TerraScaleRequestOptions SingleAttempt = new() { MaxAttempts = 1 };

    private static readonly DashboardError UnreadableResponse = new(
        "Unexpected response",
        "The container service returned data this console cannot read. Refresh to try again.",
        StatusCodes.Status502BadGateway,
        DashboardTones.Danger,
        "unexpected_response");

    private const int MaxDetailConcurrency = 6;

    internal static async ValueTask<ContainersTabModel> LoadAsync(
        TerraScaleClient client,
        string projectId,
        ProjectInfo? initialProject,
        bool containersEnabled,
        bool containerUsageEnabled,
        CancellationToken cancellationToken)
    {
        var hasInitial = initialProject?.Id == projectId;
        if (hasInitial)
        {
            if (initialProject!.Role != ProjectRoles.Owner)
            {
                return new ContainersTabModel(initialProject.Id, ContainersAccess.OwnerOnly, []);
            }

            if (!containersEnabled)
            {
                return new ContainersTabModel(initialProject.Id, ContainersAccess.Disabled, []);
            }
        }

        var projectTask = hasInitial ? null : client.Projects.GetProjectAsync(projectId, cancellationToken);
        var listTask = containersEnabled ? client.Apps.ListContainersAsync(projectId, cancellationToken) : null;
        var usageTask = containersEnabled && containerUsageEnabled ? client.Apps.GetContainerUsageAsync(projectId, cancellationToken) : null;

        try
        {
            if (projectTask is not null && listTask is not null)
            {
                await Task.WhenAll(projectTask, listTask);
            }

            ProjectInfo project;
            if (hasInitial)
            {
                project = initialProject!;
            }
            else
            {
                var outcome = await projectTask!;
                if (outcome is ApiFailure failure)
                {
                    return new ContainersTabModel(projectId, ContainersAccess.Owner, [], DashboardErrorMapper.Map(failure));
                }

                project = outcome switch
                {
                    ProjectInfo info => info,
                    ApiFailure => default!,
                };

                if (project.Role != ProjectRoles.Owner)
                {
                    return new ContainersTabModel(project.Id, ContainersAccess.OwnerOnly, []);
                }

                if (!containersEnabled)
                {
                    return new ContainersTabModel(project.Id, ContainersAccess.Disabled, []);
                }
            }

            var listed = await listTask!;
            var model = listed switch
            {
                ApiFailure { Code: DisabledCode } => new ContainersTabModel(project.Id, ContainersAccess.Disabled, []),
                ApiFailure { Code: OwnerSessionCode } => new ContainersTabModel(project.Id, ContainersAccess.OwnerOnly, []),
                ApiFailure failure when failure.StatusCode == StatusCodes.Status403Forbidden => new ContainersTabModel(project.Id, ContainersAccess.OwnerOnly, []),
                ApiFailure failure => new ContainersTabModel(project.Id, ContainersAccess.Owner, [], DashboardErrorMapper.Map(failure)),
                JsonElement body => ContainerJson.Services(body) is { } services
                    ? new ContainersTabModel(project.Id, ContainersAccess.Owner, await DetailsAsync(client, project.Id, services, cancellationToken))
                    : new ContainersTabModel(project.Id, ContainersAccess.Owner, [], UnreadableResponse),
            };

            if (model.Access != ContainersAccess.Owner || model.Error is not null)
            {
                return model;
            }

            if (usageTask is null)
            {
                return model with { UsageCollected = false };
            }

            var usage = await usageTask;
            return usage switch
            {
                ApiFailure { Code: UsageOffCode } => model with { UsageCollected = false },
                ApiFailure failure => model with { UsageError = DashboardErrorMapper.Map(failure) },
                JsonElement body => ContainerJson.Usage(body) is { } view
                    ? model with { Usage = view }
                    : model with { UsageError = UnreadableResponse },
            };
        }
        finally
        {
            await ObserveAsync(listTask);
            await ObserveAsync(usageTask);
        }
    }

    private static async ValueTask ObserveAsync<T>(Task<T>? task)
    {
        if (task is null || task.IsCompletedSuccessfully)
        {
            return;
        }

        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<IReadOnlyList<ContainerServiceView>> DetailsAsync(
        TerraScaleClient client,
        string projectId,
        IReadOnlyList<ContainerServiceView> services,
        CancellationToken cancellationToken)
    {
        if (services.Count == 0)
        {
            return [];
        }

        var merged = new ContainerServiceView[services.Count];
        var pending = new List<int>(services.Count);
        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].HistoryLoaded)
            {
                merged[i] = services[i];
            }
            else
            {
                pending.Add(i);
            }
        }

        if (pending.Count > 0)
        {
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(MaxDetailConcurrency, pending.Count),
                CancellationToken = cancellationToken,
            };
            await Parallel.ForEachAsync(pending, options, async (index, ct) =>
            {
                var listed = services[index];
                var detail = await client.Apps.GetContainerAsync(projectId, listed.Service, ct);
                merged[index] = detail switch
                {
                    ApiFailure { Code: WrongRegionCode } => listed with { ManagedInRegion = listed.Region },
                    ApiFailure failure => listed with { DetailError = DashboardErrorMapper.Map(failure) },
                    JsonElement body => ContainerJson.Detail(body) ?? listed with { DetailError = UnreadableResponse },
                };
            });
        }

        return [.. merged.OrderBy(static service => service.Service, StringComparer.Ordinal)];
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeployAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var service = form["service"];
        var repository = form["repository"];
        var image = form["image"].Trim();
        if (service.Length == 0 || repository.Length == 0 || !TryVersion(form["expectedVersion"], out var expected))
        {
            return new ConsoleInvalid("Refresh Containers", "Review the current release before requesting a new one.");
        }

        if (!IsPinned(repository, image))
        {
            return new ConsoleInvalid(
                "Pin the image by digest",
                $"Use {repository}{ContainersTabModel.DigestPrefix} followed by 64 lowercase hex characters. Tags are not accepted.");
        }

        using var once = client.WithRequestOptions(SingleAttempt);
        return await once.Apps.DeployContainerAsync(projectId, service, image, expected, cancellationToken) switch
        {
            JsonElement body => Accepted(body, service, ContainersTabModel.DeployFormId(service)),
            ApiFailure failure => Rejected(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> RollbackAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var service = form["service"];
        if (service.Length == 0
            || !TryVersion(form["expectedVersion"], out var expected)
            || !TryVersion(form["toVersion"], out var target)
            || target <= 0
            || target >= expected)
        {
            return new ConsoleInvalid("Choose an earlier release", "Refresh Containers and pick a release the operator reported as active.");
        }

        using var once = client.WithRequestOptions(SingleAttempt);
        return await once.Apps.RollbackContainerAsync(projectId, service, expected, target, cancellationToken) switch
        {
            JsonElement body => Accepted(body, service, null),
            ApiFailure failure => Rejected(failure),
        };
    }

    internal static bool IsPinned(string repository, string image)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(image);
        var prefix = repository + ContainersTabModel.DigestPrefix;
        return image.Length == prefix.Length + 64
            && image.StartsWith(prefix, StringComparison.Ordinal)
            && image.AsSpan(prefix.Length).ContainsAnyExcept(LowerHex) is false;
    }

    private static bool TryVersion(string value, out long version) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out version) && version >= 0;

    private static ConsoleCommandOutcome Accepted(JsonElement body, string service, string? resetFormId)
    {
        if (ContainerJson.Accepted(body) is not { } accepted)
        {
            return new ConsoleInvalid("Check the release history", "The request was sent but the response could not be read. Refresh Containers before trying again.");
        }

        var version = ContainersTabModel.VersionLabel(accepted.Version);
        return accepted.Replayed
            ? new ConsoleApplied(resetFormId, DashboardTones.Info,
                $"This exact request was already recorded as {version} of {service}. Nothing new was requested.", "Already requested")
            : new ConsoleApplied(resetFormId, DashboardTones.Ok,
                $"{version} of {service} is recorded. The operator will report the rollout result.", "Release requested");
    }

    private static ConsoleCommandOutcome Rejected(ApiFailure failure) => failure.Code switch
    {
        "version_conflict" or "idempotency_key_reused" => new ConsoleInvalid("The service changed", "Another release was requested. Refresh Containers and review the latest version first."),
        "release_in_progress" => new ConsoleInvalid("A release is still waiting", failure.Message + " Wait until the operator applies it or reports a failure."),
        "release_unchanged" => new ConsoleInvalid("Already active", failure.Message),
        "release_limit" => new ConsoleInvalid("Daily release limit reached", failure.Message),
        "nothing_to_roll_back" or "rollback_target_invalid" => new ConsoleInvalid("Can’t roll back to that release", failure.Message),
        "digest_not_allowed" => new ConsoleInvalid("Image approval changed", "Refresh Containers to see the current approved images."),
        "validation_error" => new ConsoleInvalid("Check the image", failure.Message),
        WrongRegionCode => new ConsoleInvalid("Managed in another region", failure.Message),
        DisabledCode => new ConsoleInvalid("Container releases are off", "This deployment no longer accepts container release requests."),
        "container_service_not_found" => new ConsoleInvalid("Service not approved", "The operator no longer approves this service for the project. Refresh Containers."),
        _ => new ConsoleApiFailed(failure),
    };
}
