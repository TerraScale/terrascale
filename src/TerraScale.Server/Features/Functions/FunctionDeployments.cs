using TerraScale.Engine;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Features.Functions;

public sealed class FunctionDeployments(FunctionStore store, FunctionService functions, TimeProvider time) : IDisposable
{
    public void Dispose() => writes.Dispose();

    public static readonly TimeSpan HaltWindow = TimeSpan.FromMinutes(5);
    public const double HaltPoints = 5.0;
    public const int HaltMinimumCalls = 20;

    private readonly ConcurrentDictionary<string, RolloutWindow> windows = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim writes = new(1, 1);

    public static int MaxEnvironments(string plan) => plan switch
    {
        "hobby" => 3,
        "pro" => 11,
        "scale" => 25,
        "enterprise" or "platform" => 50,
        _ => 1,
    };

    public static string DeploymentId(string projectId, string function, string environment) => FunctionStore.Id(projectId, function, environment);

    private static string EnvironmentId(string projectId, string environment) => FunctionStore.Id(projectId, environment);

    public EnvironmentRecord Production(string projectId) =>
        new(projectId, FunctionNames.Production, DateTimeOffset.UnixEpoch, new Dictionary<string, string>(), new Dictionary<string, string>(), false);

    public async ValueTask<FunctionResult<IReadOnlyList<EnvironmentRecord>>> EnvironmentsAsync(string projectId, CancellationToken cancellationToken)
    {
        if (await store.ListAllAsync<EnvironmentRecord>(FunctionStore.Environments, new StoreKeys(projectId), 100, cancellationToken) is not StorePage<EnvironmentRecord> page)
        {
            return FunctionProblem.Storage(new StoreFailed("the environments could not be read"));
        }

        var all = page.Items.ToList();
        if (all.All(static environment => environment.Name != FunctionNames.Production))
        {
            all.Insert(0, Production(projectId));
        }

        return all.OrderBy(static environment => environment.Name == FunctionNames.Production ? 0 : 1).ThenBy(static environment => environment.Name, StringComparer.Ordinal).ToList();
    }

    public async ValueTask<FunctionResult<EnvironmentRecord>> EnvironmentAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        if (!FunctionNames.IsEnvironment(name))
        {
            return FunctionProblem.EnvironmentMissing(name);
        }

        return await store.GetAsync<EnvironmentRecord>(FunctionStore.Environments, EnvironmentId(projectId, name), cancellationToken) switch
        {
            EnvironmentRecord found => found,
            StoreMissing when name == FunctionNames.Production => Production(projectId),
            StoreMissing => FunctionProblem.EnvironmentMissing(name),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
    }

    public async ValueTask<FunctionResult<EnvironmentRecord>> CreateEnvironmentAsync(string projectId, string plan, string? name, CancellationToken cancellationToken)
    {
        if (!FunctionNames.IsEnvironment(name))
        {
            return FunctionProblem.Invalid("Environment names match ^[a-z][a-z0-9-]{0,31}$.");
        }

        await writes.WaitAsync(cancellationToken);
        try
        {
            var existing = await EnvironmentsAsync(projectId, cancellationToken);
            if (existing is not IReadOnlyList<EnvironmentRecord> all)
            {
                return FunctionProblem.Of(existing);
            }

            if (all.Any(environment => environment.Name == name))
            {
                return FunctionProblem.Conflict("conflict", $"The environment {name} already exists.");
            }

            if (all.Count >= MaxEnvironments(plan))
            {
                return FunctionProblem.PlanLimit($"The {plan} plan allows {MaxEnvironments(plan)} function environments, production included.");
            }

            var record = new EnvironmentRecord(projectId, name!, time.GetUtcNow(), new Dictionary<string, string>(), new Dictionary<string, string>(), false);
            return await SaveEnvironmentAsync(record, cancellationToken);
        }
        finally
        {
            writes.Release();
        }
    }

    public async ValueTask<FunctionResult<EnvironmentRecord>> PatchEnvironmentAsync(string projectId, string name, EnvironmentSettings? settings, bool mayMapDatabases, CancellationToken cancellationToken)
    {
        var current = await EnvironmentAsync(projectId, name, cancellationToken);
        if (current is not EnvironmentRecord record)
        {
            return current;
        }

        if (settings is null)
        {
            return record;
        }

        foreach (var (alias, database) in settings.Databases ?? new Dictionary<string, string>())
        {
            if (!Identifiers.IsValidName(alias) || !Identifiers.IsValidName(database))
            {
                return FunctionProblem.Invalid($"The database mapping {alias} to {database} names an invalid database.");
            }
        }

        if (!mayMapDatabases && settings.Databases is { } mapped
            && (mapped.Count != record.Databases.Count || mapped.Any(pair => !record.Databases.TryGetValue(pair.Key, out var database) || database != pair.Value)))
        {
            return MappingRefused();
        }

        var values = settings.Values ?? record.Settings;
        if (values.Count > 100 || values.Any(static pair => pair.Key.Length is 0 or > 64 || pair.Value.Length > 4096))
        {
            return FunctionProblem.Invalid("Settings hold at most 100 values, with names up to 64 characters and values up to 4 KiB.");
        }

        var updated = record with
        {
            CreatedAt = record.CreatedAt == DateTimeOffset.UnixEpoch ? time.GetUtcNow() : record.CreatedAt,
            Databases = settings.Databases ?? record.Databases,
            Settings = values,
            AllowInsecureHttp = settings.AllowInsecureHttp ?? record.AllowInsecureHttp,
        };
        return await SaveEnvironmentAsync(updated, cancellationToken);
    }

    public async ValueTask<FunctionResult<EnvironmentRecord>> DeleteEnvironmentAsync(string projectId, string name, bool mayMapDatabases, CancellationToken cancellationToken)
    {
        if (name == FunctionNames.Production)
        {
            return FunctionProblem.Conflict("conflict", "The production environment cannot be deleted.");
        }

        var current = await EnvironmentAsync(projectId, name, cancellationToken);
        if (current is not EnvironmentRecord record)
        {
            return current;
        }

        if (!mayMapDatabases && record.Databases.Count > 0)
        {
            return MappingRefused();
        }

        if (await store.ListAllAsync<DeploymentRecord>(FunctionStore.Deployments, new StoreKeys(projectId), 5000, cancellationToken) is StorePage<DeploymentRecord> deployments)
        {
            foreach (var deployment in deployments.Items.Where(deployment => deployment.Environment == name))
            {
                _ = await store.DeleteAsync(FunctionStore.Deployments, DeploymentId(projectId, deployment.Function, name), cancellationToken);
            }
        }

        if (await store.ListAllAsync<SecretRecord>(FunctionStore.Secrets, new StoreKeys(projectId, null, name), 1000, cancellationToken) is StorePage<SecretRecord> secrets)
        {
            foreach (var secret in secrets.Items)
            {
                _ = await store.DeleteAsync(FunctionStore.Secrets, FunctionSecrets.Id(projectId, name, secret.Name), cancellationToken);
            }
        }

        return await store.DeleteAsync(FunctionStore.Environments, EnvironmentId(projectId, name), cancellationToken) switch
        {
            StoreWritten => record,
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
    }

    private static FunctionProblem MappingRefused() =>
        new(StatusCodes.Status403Forbidden, "grant_exceeds_caller", "This API key cannot change which databases functions reach, because it cannot read and write the project's databases itself.");

    private async ValueTask<FunctionResult<EnvironmentRecord>> SaveEnvironmentAsync(EnvironmentRecord record, CancellationToken cancellationToken) =>
        await store.PutAsync(FunctionStore.Environments, EnvironmentId(record.ProjectId, record.Name), new StoreKeys(record.ProjectId, null, record.Name), record, cancellationToken) switch
        {
            StoreWritten => record,
            StoreFailed failed => FunctionProblem.Storage(failed),
        };

    public async ValueTask<FunctionResult<DeploymentRecord>> DeploymentAsync(string projectId, string function, string environment, CancellationToken cancellationToken) =>
        await store.GetAsync<DeploymentRecord>(FunctionStore.Deployments, DeploymentId(projectId, function, environment), cancellationToken) switch
        {
            DeploymentRecord found => found,
            StoreMissing => new DeploymentRecord(projectId, function, environment, null, 0, null, null, false, [], time.GetUtcNow()),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };

    public async ValueTask<FunctionResult<IReadOnlyList<DeploymentRecord>>> DeploymentsAsync(string projectId, string function, CancellationToken cancellationToken) =>
        await store.ListAllAsync<DeploymentRecord>(FunctionStore.Deployments, new StoreKeys(projectId, function), 100, cancellationToken) switch
        {
            StorePage<DeploymentRecord> page => page.Items.ToList(),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };

    public async ValueTask<FunctionResult<DeploymentRecord>> ActivateAsync(FunctionRecord function, EnvironmentRecord environment, string? version, string? reason, CreatorRecord by, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(function);
        if (version is null)
        {
            return FunctionProblem.Invalid("Name the version to activate by its id.");
        }

        var found = await functions.VersionAsync(function, version, cancellationToken);
        if (found is not VersionRecord target)
        {
            return FunctionProblem.Of(found);
        }

        if (target.State != "ready")
        {
            return FunctionProblem.Conflict("version_not_ready", $"Version {target.Number} is {target.State}; only a ready version can be activated.");
        }

        if (reason is { Length: > 500 })
        {
            return FunctionProblem.Invalid("An activation reason is at most 500 characters.");
        }

        await writes.WaitAsync(cancellationToken);
        try
        {
            var current = await DeploymentAsync(function.ProjectId, function.Name, environment.Name, cancellationToken);
            if (current is not DeploymentRecord deployment)
            {
                return current;
            }

            var now = time.GetUtcNow();
            var kind = deployment.ActiveNumber > target.Number ? "rollback" : "activate";
            var next = deployment with
            {
                ActiveVersionId = target.Id,
                ActiveNumber = target.Number,
                ActivatedAt = now,
                Candidate = null,
                UpdatedAt = now,
            };
            windows.TryRemove(DeploymentId(function.ProjectId, function.Name, environment.Name), out _);
            return await SaveAsync(next, new ActivationRecord(Ulid.NewUlid(now).ToString(), function.ProjectId, function.Name, environment.Name, kind, target.Id, target.Number, null, reason, by, now), cancellationToken);
        }
        finally
        {
            writes.Release();
        }
    }

    public async ValueTask<FunctionResult<DeploymentRecord>> PatchAsync(FunctionRecord function, EnvironmentRecord environment, EnvironmentPatchRequest patch, CreatorRecord by, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentNullException.ThrowIfNull(patch);
        VersionRecord? candidate = null;
        if (patch.Candidate is { } asked)
        {
            if (asked.Version is null || asked.Percent is not (>= 1 and <= 99))
            {
                return FunctionProblem.Invalid("A candidate needs a version and a percent from 1 to 99.");
            }

            var found = await functions.VersionAsync(function, asked.Version, cancellationToken);
            if (found is not VersionRecord version)
            {
                return FunctionProblem.Of(found);
            }

            if (version.State != "ready")
            {
                return FunctionProblem.Conflict("version_not_ready", $"Version {version.Number} is {version.State}; only a ready version can receive traffic.");
            }

            candidate = version;
        }

        await writes.WaitAsync(cancellationToken);
        try
        {
            var current = await DeploymentAsync(function.ProjectId, function.Name, environment.Name, cancellationToken);
            if (current is not DeploymentRecord deployment)
            {
                return current;
            }

            var now = time.GetUtcNow();
            ActivationRecord? activation = null;
            if (candidate is not null)
            {
                if (deployment.ActiveVersionId is null)
                {
                    return FunctionProblem.Conflict("conflict", "Activate a version before starting a gradual rollout.");
                }

                if (candidate.Id == deployment.ActiveVersionId)
                {
                    return FunctionProblem.Conflict("conflict", $"Version {candidate.Number} is already active.");
                }

                var keepStart = deployment.Candidate?.VersionId == candidate.Id ? deployment.Candidate.StartedAt : now;
                deployment = deployment with { Candidate = new CandidateRecord(candidate.Id, candidate.Number, patch.Candidate!.Percent!.Value, keepStart, null, null) };
                windows.TryRemove(DeploymentId(function.ProjectId, function.Name, environment.Name), out _);
                activation = new ActivationRecord(Ulid.NewUlid(now).ToString(), function.ProjectId, function.Name, environment.Name, "candidate", candidate.Id, candidate.Number, patch.Candidate.Percent, null, by, now);
            }
            else if (patch.EndCandidate == true && deployment.Candidate is { } ended)
            {
                deployment = deployment with { Candidate = null };
                activation = new ActivationRecord(Ulid.NewUlid(now).ToString(), function.ProjectId, function.Name, environment.Name, "end_candidate", ended.VersionId, ended.Number, null, null, by, now);
            }

            if (patch.TriggersPaused is { } paused)
            {
                deployment = deployment with { TriggersPaused = paused };
            }

            if (patch.Triggers is { Count: > 0 } triggers)
            {
                var set = deployment.PausedTriggers.ToHashSet(StringComparer.Ordinal);
                foreach (var trigger in triggers)
                {
                    _ = trigger.Paused ? set.Add(trigger.Id) : set.Remove(trigger.Id);
                }

                deployment = deployment with { PausedTriggers = [.. set.Order(StringComparer.Ordinal)] };
            }

            return await SaveAsync(deployment with { UpdatedAt = now }, activation, cancellationToken);
        }
        finally
        {
            writes.Release();
        }
    }

    private async ValueTask<FunctionResult<DeploymentRecord>> SaveAsync(DeploymentRecord deployment, ActivationRecord? activation, CancellationToken cancellationToken)
    {
        var id = DeploymentId(deployment.ProjectId, deployment.Function, deployment.Environment);
        if (await store.PutAsync(FunctionStore.Deployments, id, new StoreKeys(deployment.ProjectId, deployment.Function, deployment.Environment), deployment, cancellationToken) is StoreFailed failed)
        {
            return FunctionProblem.Storage(failed);
        }

        if (activation is not null)
        {
            _ = await store.PutAsync(FunctionStore.Activations, activation.Id, new StoreKeys(activation.ProjectId, activation.Function, activation.Environment), activation, cancellationToken);
        }

        return deployment;
    }

    public static bool ChoosesCandidate(DeploymentRecord deployment, string invocationId)
    {
        if (deployment.Candidate is not { HaltedAt: null } candidate)
        {
            return false;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(invocationId));
        return BitConverter.ToUInt32(hash, 0) % 100 < candidate.Percent;
    }

    public async ValueTask ObserveAsync(DeploymentRecord deployment, bool candidate, bool failed, CancellationToken cancellationToken)
    {
        if (deployment.Candidate is not { HaltedAt: null } running)
        {
            return;
        }

        var key = DeploymentId(deployment.ProjectId, deployment.Function, deployment.Environment);
        var window = windows.GetOrAdd(key, static _ => new RolloutWindow());
        var now = time.GetUtcNow();
        if (window.Record(now, candidate, failed) is not { } halt)
        {
            return;
        }

        await writes.WaitAsync(cancellationToken);
        try
        {
            if (await DeploymentAsync(deployment.ProjectId, deployment.Function, deployment.Environment, cancellationToken) is DeploymentRecord current
                && current.Candidate is { HaltedAt: null } still && still.VersionId == running.VersionId)
            {
                var reason = $"error_rate: the candidate failed {halt.Candidate:0.0}% of calls against {halt.Baseline:0.0}% for the active version over the last 5 minutes";
                var halted = current with { Candidate = still with { HaltedAt = now, HaltReason = reason }, UpdatedAt = now };
                _ = await SaveAsync(halted, new ActivationRecord(Ulid.NewUlid(now).ToString(), current.ProjectId, current.Function, current.Environment, "halt", still.VersionId, still.Number, still.Percent, reason, new CreatorRecord("system", "rollout", "Automatic halt"), now), cancellationToken);
            }
        }
        finally
        {
            writes.Release();
        }
    }

    private sealed record HaltRates(double Candidate, double Baseline);

    private sealed class RolloutWindow
    {
        private readonly Lock gate = new();
        private readonly Queue<(DateTimeOffset At, bool Candidate, bool Failed)> calls = new();

        public HaltRates? Record(DateTimeOffset now, bool candidate, bool failed)
        {
            lock (gate)
            {
                calls.Enqueue((now, candidate, failed));
                while (calls.Count > 0 && (now - calls.Peek().At > HaltWindow || calls.Count > 50_000))
                {
                    _ = calls.Dequeue();
                }

                var candidateCalls = calls.Count(static call => call.Candidate);
                var baselineCalls = calls.Count - candidateCalls;
                if (candidateCalls < HaltMinimumCalls)
                {
                    return null;
                }

                var candidateRate = 100.0 * calls.Count(static call => call.Candidate && call.Failed) / candidateCalls;
                var baselineRate = baselineCalls == 0 ? 0 : 100.0 * calls.Count(static call => !call.Candidate && call.Failed) / baselineCalls;
                return candidateRate - baselineRate > HaltPoints ? new HaltRates(candidateRate, baselineRate) : null;
            }
        }
    }
}
