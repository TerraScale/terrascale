using System.Collections.Concurrent;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.DashboardPreferences;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed partial class PersonalTenants(
    TenantCatalog catalog,
    PersonalTenantJobs jobs,
    TenantDatabaseActivation activation,
    SystemStore systemStore,
    DocumentEngine engine,
    DeletedAccounts deletedAccounts,
    ServerConfig config,
    TimeProvider timeProvider,
    ILogger<PersonalTenants> logger)
{
    private const int QueueCapacity = 10_000;
    private const int MaxHealCooldowns = 10_000;
    private const string EmailFieldName = "email";
    private const string EmailFieldType = "email";

    private readonly Channel<PersonalTenantSignal> _work = Channel.CreateBounded<PersonalTenantSignal>(
        new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    private static readonly TimeSpan HealCooldown = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _healed = new(StringComparer.Ordinal);

    private readonly TaskCompletionSource _consoleWorkspace = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record ConsoleSettings(TenancySettings Settings);

    private readonly union PresenceOutcome(PersonalTenantReady, SystemNotFound, SystemStorageError);

    private readonly union ConsoleSettingsOutcome(ConsoleSettings, PersonalTenantRetry);

    public IAsyncEnumerable<PersonalTenantSignal> ReadWorkAsync(CancellationToken cancellationToken) =>
        _work.Reader.ReadAllAsync(cancellationToken);

    public Task ConsoleWorkspaceReady => _consoleWorkspace.Task;

    public async ValueTask<TransactionOperation?> RegistrationJobAsync(AppKey key, AppUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(user);
        var settings = await catalog.GetSettingsAsync(key.ProjectId, cancellationToken);
        return settings switch
        {
            TenancySettings { PersonalDatabases: false } => null,
            TenancySettings or SystemStorageError => jobs.RegistrationJob(HostedSignal(key, user)),
        };
    }

    private static PersonalTenantSignal HostedSignal(AppKey key, AppUser user) =>
        new(key.ProjectId, key.Id, user.Id, user.Email, user.Email);

    public void HostedUserSignedIn(AppKey key, AppUser user)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(user);
        Enqueue(HostedSignal(key, user));
    }

    public void ConsoleSessionIssued(UserInfo user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (config.PlatformSplit)
        {
            Enqueue(ConsoleSignal(user.Id));
        }
    }

    public void ConsoleWorkspaceProvisioned(string ownerUserId)
    {
        if (!config.PlatformSplit)
        {
            return;
        }

        Enqueue(ConsoleSignal(ownerUserId));
        _consoleWorkspace.TrySetResult();
    }

    public static PersonalTenantSignal ConsoleSignal(string userId) =>
        new(PlatformIdentity.ProjectId, DashboardPreferencesSchema.ConsoleAppId, userId, string.Empty, null);

    public static string TenantIdOf(PersonalTenantSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        return TenantIdentity.TenantId(signal.ProjectId, TenancyRules.PersonType, TenantIdentity.PersonalExternalId(signal.AppId, signal.UserId));
    }

    public async ValueTask<PersonalTenantOutcome> HealConsoleAsync(string userId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (_healed.TryGetValue(userId, out var last) && now - last < HealCooldown)
        {
            return Retry("Personal console preferences were checked moments ago.");
        }

        if (_healed.Count >= MaxHealCooldowns)
        {
            _healed.Clear();
        }

        _healed[userId] = now;
        var signal = ConsoleSignal(userId);
        var outcome = await EnsureAsync(signal, cancellationToken);
        await SettleAsync(signal, outcome, cancellationToken);
        if (outcome is PersonalTenantReady)
        {
            _healed.TryRemove(userId, out _);
        }

        return outcome;
    }

    public async ValueTask SettleAsync(PersonalTenantSignal signal, PersonalTenantOutcome outcome, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var tenantId = TenantIdOf(signal);
        var written = outcome switch
        {
            PersonalTenantReady => await jobs.ClearAsync(tenantId, cancellationToken),
            PersonalTenantSkipped => await jobs.ClearAsync(tenantId, cancellationToken),
            PersonalTenantRetry retry => await RecordRetryAsync(tenantId, signal, retry, cancellationToken),
        };
        var failure = written switch
        {
            PersonalTenantJobSaved => null,
            SystemStorageError error => error.Message,
        };
        if (failure is not null)
        {
            LogJobWriteFailed(logger, tenantId, failure);
        }
    }

    public async ValueTask<PersonalTenantOutcome> EnsureAsync(PersonalTenantSignal signal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (IsConsole(signal))
        {
            return await EnsureConsoleAsync(signal, cancellationToken);
        }

        var project = await systemStore.GetProjectAsync(signal.ProjectId, cancellationToken);
        return project switch
        {
            ProjectInfo found => await EnsureInProjectAsync(found, signal, cancellationToken),
            SystemNotFound => new PersonalTenantSkipped("The project no longer exists."),
            SystemStorageError error => Retry(error.Message),
        };
    }

    public async ValueTask<PersonalTenantEraseOutcome> EraseConsoleAsync(string userId, CancellationToken cancellationToken)
    {
        var signal = ConsoleSignal(userId);
        var tenantId = TenantIdOf(signal);
        var cleared = await jobs.ClearAsync(tenantId, cancellationToken);
        if (cleared is SystemStorageError clearFailure)
        {
            return clearFailure;
        }

        return await EraseTenantAsync(tenantId, cancellationToken);
    }

    private async ValueTask<PersonalTenantOutcome> EnsureConsoleAsync(PersonalTenantSignal signal, CancellationToken cancellationToken)
    {
        if (!config.PlatformSplit)
        {
            return new PersonalTenantSkipped("Console preferences need the split platform layout.");
        }

        if (deletedAccounts.IsDeleted(signal.UserId))
        {
            return new PersonalTenantSkipped("The account was deleted.");
        }

        var user = await systemStore.GetConsoleUserAsync(signal.UserId, cancellationToken);
        return user switch
        {
            UserInfo found => await EnsureConsoleProjectAsync(
                signal with { DisplayName = found.Name.Trim().Length > 0 ? found.Name : found.Email, Email = found.Email },
                cancellationToken),
            UserNotFound => new PersonalTenantSkipped("The account no longer exists."),
            SystemStorageError error => Retry(error.Message),
        };
    }

    private async ValueTask<PersonalTenantOutcome> EnsureConsoleProjectAsync(PersonalTenantSignal signal, CancellationToken cancellationToken)
    {
        var project = await systemStore.GetProjectAsync(PlatformIdentity.ProjectId, cancellationToken);
        return project switch
        {
            ProjectInfo found => await EnsureInProjectAsync(found, signal, cancellationToken),
            SystemNotFound => Retry("The internal TerraScale project is not provisioned yet.", PersonalIssueReasons.Platform),
            SystemStorageError error => Retry(error.Message),
        };
    }

    private async ValueTask<PersonalTenantOutcome> EnsureInProjectAsync(ProjectInfo project, PersonalTenantSignal signal, CancellationToken cancellationToken)
    {
        var settings = await catalog.GetSettingsAsync(project.Id, cancellationToken);
        return settings switch
        {
            TenancySettings current when IsConsole(signal) && !HasConsoleSpec(current) =>
                await EnsureConsoleSettingsAsync(project, current, cancellationToken) switch
                {
                    ConsoleSettings bootstrapped => await EnsureEnabledAsync(project, bootstrapped.Settings, signal, cancellationToken),
                    PersonalTenantRetry retry => retry,
                },
            TenancySettings { PersonalDatabases: false } => new PersonalTenantSkipped("Personal databases are not enabled for this project."),
            TenancySettings current => await EnsureEnabledAsync(project, current, signal, cancellationToken),
            SystemStorageError error => Retry(error.Message),
        };
    }

    private async ValueTask<ConsoleSettingsOutcome> EnsureConsoleSettingsAsync(ProjectInfo project, TenancySettings current, CancellationToken cancellationToken)
    {
        var updated = await catalog.UpdateSettingsAsync(project, WithConsoleSpec(current), cancellationToken);
        return updated switch
        {
            TenancySettings stored => new ConsoleSettings(stored),
            SystemValidation invalid => new PersonalTenantRetry($"Console tenancy settings were rejected: {invalid.Message}", true, PersonalIssueReasons.Settings),
            SystemConflict conflict => Retry(conflict.Message, PersonalIssueReasons.Conflict),
            SystemStorageError error => Retry(error.Message),
        };
    }

    private async ValueTask<PersonalTenantOutcome> EnsureEnabledAsync(
        ProjectInfo project,
        TenancySettings settings,
        PersonalTenantSignal signal,
        CancellationToken cancellationToken)
    {
        if (settings.Types.FirstOrDefault(static type => string.Equals(type.Key, TenancyRules.PersonType, StringComparison.Ordinal)) is not { } person)
        {
            return new PersonalTenantSkipped("Personal databases are not enabled for this project.");
        }

        var present = await PresentAsync(project.Id, TenantIdentity.PersonalExternalId(signal.AppId, signal.UserId), person.Databases ?? [], cancellationToken);
        return present switch
        {
            PersonalTenantReady ready => ready,
            SystemNotFound => Map(await catalog.EnsurePersonalTenantAsync(
                project,
                signal.AppId,
                signal.UserId,
                DisplayName(signal),
                Attributes(person, signal),
                cancellationToken)),
            SystemStorageError error => Retry(error.Message),
        };
    }

    private async ValueTask<PresenceOutcome> PresentAsync(
        string projectId,
        string externalId,
        IReadOnlyList<TenantDatabaseSpec> specs,
        CancellationToken cancellationToken) =>
        await systemStore.FindTenantAsync(projectId, TenancyRules.PersonType, externalId, cancellationToken) switch
        {
            TenantInfo tenant => await DatabasesPresentAsync(projectId, tenant.Id, specs, cancellationToken),
            SystemNotFound missing => missing,
            SystemStorageError error => error,
        };

    private async ValueTask<PresenceOutcome> DatabasesPresentAsync(
        string projectId,
        string tenantId,
        IReadOnlyList<TenantDatabaseSpec> specs,
        CancellationToken cancellationToken)
    {
        foreach (var spec in specs)
        {
            var database = await systemStore.GetDatabaseByIdAsync(projectId, TenantIdentity.DatabaseId(projectId, tenantId, spec), cancellationToken);
            switch (database)
            {
                case DatabaseInfo:
                    break;
                case SystemNotFound missing:
                    return missing;
                case SystemStorageError error:
                    return error;
            }
        }

        return new PersonalTenantReady(tenantId);
    }

    private async ValueTask<PersonalTenantEraseOutcome> EraseTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        var spec = new DatabaseDirectorySpec(new TenantDirectoryMode(tenantId, null, null), null, 50, null, true);
        while (true)
        {
            var result = await systemStore.QueryDatabaseDirectoryAsync(PlatformIdentity.ProjectId, spec, cancellationToken);
            var page = result switch
            {
                DatabaseDirectorySlice slice => slice,
                SystemValidation => null,
                SystemStorageError => null,
            };
            if (page is null)
            {
                return new SystemStorageError("Could not list the personal databases to erase.");
            }

            foreach (var database in page.Items)
            {
                if (database.Tenant?.TenantId != tenantId
                    || TenantAccess.Verify(PlatformIdentity.ProjectId, database) is not VerifiedTenantBinding)
                {
                    return new SystemStorageError("The personal database binding does not match its tenant.");
                }

                var removed = await systemStore.DeleteDatabaseAsync(PlatformIdentity.ProjectId, database.Name, cancellationToken);
                SystemStorageError? failure = removed switch
                {
                    bool => null,
                    SystemNotFound => null,
                    SystemStorageError error => error,
                };
                if (failure is { } stopped)
                {
                    return stopped;
                }

                await activation.ForgetAsync(database, cancellationToken);
            }

            if (page.NextCursor is null)
            {
                break;
            }
        }

        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, SystemStore.TenantsCol, tenantId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new PersonalTenantErased(),
            DocumentNotFound => new PersonalTenantErased(),
            CollectionNotFound => new PersonalTenantErased(),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PersonalTenantJobWriteOutcome> RecordRetryAsync(
        string tenantId,
        PersonalTenantSignal signal,
        PersonalTenantRetry retry,
        CancellationToken cancellationToken)
    {
        LogProvisionDeferred(logger, tenantId, retry.Reason);
        return await jobs.RecordAsync(tenantId, signal, retry, cancellationToken);
    }

    private void Enqueue(PersonalTenantSignal signal)
    {
        if (!_work.Writer.TryWrite(signal))
        {
            LogQueueFull(logger, TenantIdOf(signal));
        }
    }

    private static PersonalTenantOutcome Map(TenantEnsureOutcome outcome) => outcome switch
    {
        TenantProvisioned provisioned => new PersonalTenantReady(provisioned.Tenant.Id),
        TenancyNotEnabled disabled => new PersonalTenantSkipped(disabled.Message),
        SystemValidation invalid => new PersonalTenantRetry(invalid.Message, true, PersonalIssueReasons.Settings),
        SystemConflict conflict => Retry(conflict.Message, PersonalIssueReasons.Conflict),
        TenancyFeatureDisabled => new PersonalTenantRetry(PersonalIssueReasons.OwnerDisabled.Message, true, PersonalIssueReasons.OwnerDisabled),
        PlanLimitExceeded exceeded => new PersonalTenantRetry(
            $"The {exceeded.PlanSlug} plan allows {exceeded.Limit} for {exceeded.Resource}.",
            true,
            PersonalIssueReasons.Quota(exceeded)),
        SystemStorageError error => Retry(error.Message),
    };

    private static PersonalTenantRetry Retry(string reason) => new(reason, false, PersonalIssueReasons.Unavailable);

    private static PersonalTenantRetry Retry(string reason, PersonalIssueReason shown) => new(reason, false, shown);

    internal void Requeue(PersonalTenantSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        Enqueue(signal);
    }

    private static bool IsConsole(PersonalTenantSignal signal) =>
        PlatformIdentity.IsPlatformProject(signal.ProjectId)
        && string.Equals(signal.AppId, DashboardPreferencesSchema.ConsoleAppId, StringComparison.Ordinal);

    private static bool IsConsoleSpec(TenantDatabaseSpec spec)
    {
        var console = DashboardPreferencesSchema.PersonalSpec;
        return string.Equals(spec.Name, console.Name, StringComparison.Ordinal)
            && string.Equals(spec.Environment, console.Environment, StringComparison.Ordinal)
            && string.Equals(spec.Service, console.Service, StringComparison.Ordinal);
    }

    internal static bool HasConsoleSpec(TenancySettings settings) =>
        settings.PersonalDatabases
        && settings.Types.Any(static type => type.Key == ProjectDashboard.Type)
        && settings.Types.Any(static type =>
            string.Equals(type.Key, TenancyRules.PersonType, StringComparison.Ordinal)
            && (type.Databases ?? []).Any(IsConsoleSpec));

    internal static TenancySettings WithConsoleSpec(TenancySettings settings)
    {
        List<TenantTypeDefinition> types = [];
        var hasPerson = false;
        foreach (var type in settings.Types)
        {
            if (!string.Equals(type.Key, TenancyRules.PersonType, StringComparison.Ordinal))
            {
                types.Add(type);
                continue;
            }

            hasPerson = true;
            var specs = type.Databases ?? [];
            types.Add(specs.Any(IsConsoleSpec) ? type : type with { Databases = [.. specs, DashboardPreferencesSchema.PersonalSpec] });
        }

        if (!hasPerson)
        {
            types.Add(new TenantTypeDefinition(TenancyRules.PersonType, "Person", [], [DashboardPreferencesSchema.PersonalSpec]));
        }

        if (!types.Any(static type => type.Key == ProjectDashboard.Type))
        {
            types.Add(new TenantTypeDefinition(ProjectDashboard.Type, "Project", [], [ProjectDashboard.Spec]));
        }

        return new TenancySettings(true, types);
    }

    private static string DisplayName(PersonalTenantSignal signal)
    {
        var cleaned = string.Concat(signal.DisplayName.Trim().Where(static character => !char.IsControl(character)));
        var name = cleaned.Length > 0 ? cleaned : signal.Email ?? signal.UserId;
        return name.Length <= TenancyRules.MaxDisplayNameLength ? name : name[..TenancyRules.MaxDisplayNameLength].TrimEnd();
    }

    private static Dictionary<string, string>? Attributes(TenantTypeDefinition person, PersonalTenantSignal signal) =>
        signal.Email is { Length: > 0 } email
        && (person.Fields ?? []).Any(static field =>
            string.Equals(field.Name, EmailFieldName, StringComparison.Ordinal)
            && string.Equals(field.Type, EmailFieldType, StringComparison.Ordinal))
            ? new Dictionary<string, string>(StringComparer.Ordinal) { [EmailFieldName] = email }
            : null;

    [LoggerMessage(EventId = 7360, Level = LogLevel.Warning, Message = "Personal tenant {TenantId} was not provisioned yet and will be retried: {Reason}")]
    private static partial void LogProvisionDeferred(ILogger logger, string tenantId, string reason);

    [LoggerMessage(EventId = 7361, Level = LogLevel.Warning, Message = "Could not record the provisioning status of personal tenant {TenantId}: {Reason}")]
    private static partial void LogJobWriteFailed(ILogger logger, string tenantId, string reason);

    [LoggerMessage(EventId = 7362, Level = LogLevel.Warning, Message = "Personal tenant queue is full; {TenantId} will be provisioned on its next sign-in, request or sweep")]
    private static partial void LogQueueFull(ILogger logger, string tenantId);
}
