using TerraScale.Engine;
using System.Text.Json;
using TerraScale.Functions.Model;
using TerraScale.Functions.Runtime;

namespace TerraScale.Server.Features.Functions;

public sealed class FunctionService(FunctionStore store, FunctionArtifacts artifacts, FunctionPreparation preparation, FunctionHistory history, TimeProvider time)
{
    public static readonly TimeSpan RestoreWindow = TimeSpan.FromDays(7);
    public const int RetainedVersions = 20;
    public const int MaxRetainedVersions = 100;
    public const int MaxRejectedVersions = 10;
    public const int MaxHostLabel = 63;
    public static readonly TimeSpan RetainedAge = TimeSpan.FromDays(90);

    private readonly Lock gate = new();
    private readonly Dictionary<string, SemaphoreSlim> functionLocks = new(StringComparer.Ordinal);

    public static int MaxFunctions(string plan) => plan switch
    {
        "hobby" => 25,
        "pro" => 200,
        "scale" => 500,
        "enterprise" or "platform" => 1000,
        _ => 10,
    };

    public static string FunctionId(string projectId, string name) => FunctionStore.Id(projectId, name);

    public async ValueTask<FunctionResult<FunctionRecord>> FindAsync(string projectId, string name, bool includeDeleted, CancellationToken cancellationToken)
    {
        if (!FunctionNames.IsFunction(name))
        {
            return FunctionProblem.FunctionMissing(name);
        }

        return await store.GetAsync<FunctionRecord>(FunctionStore.Functions, FunctionId(projectId, name), cancellationToken) switch
        {
            FunctionRecord { DeletedAt: not null } when !includeDeleted => FunctionProblem.FunctionMissing(name),
            FunctionRecord record => record,
            StoreMissing => FunctionProblem.FunctionMissing(name),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
    }

    public async ValueTask<FunctionResult<FunctionRecord>> CreateAsync(FunctionCaller caller, CreateFunctionRequest? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (request?.Name is not { } name || !FunctionNames.IsFunction(name))
        {
            return FunctionProblem.Invalid("name must match ^[a-z][a-z0-9-]{0,62}$");
        }

        if (FunctionNames.Language(request.Language) is not FunctionLanguage.JavaScript)
        {
            return FunctionProblem.Invalid("language must be javascript");
        }

        if (request.Description is { Length: > 500 })
        {
            return FunctionProblem.Invalid("description is at most 500 characters");
        }

        using var held = await LockAsync(caller.ProjectId, name, cancellationToken);
        switch (await store.GetAsync<FunctionRecord>(FunctionStore.Functions, FunctionId(caller.ProjectId, name), cancellationToken))
        {
            case FunctionRecord { DeletedAt: not null }:
                return FunctionProblem.Conflict("conflict", $"The function {name} was deleted and can be restored until its restore window ends; restore it or pick another name.");
            case FunctionRecord:
                return FunctionProblem.Conflict("conflict", $"The function {name} already exists.");
            case StoreFailed failed:
                return FunctionProblem.Storage(failed);
            case StoreMissing:
                break;
        }

        switch (await store.ListAllAsync<FunctionRecord>(FunctionStore.Functions, new StoreKeys(caller.ProjectId), 5000, cancellationToken))
        {
            case StorePage<FunctionRecord> page when page.Items.Count(static record => record.DeletedAt is null) >= MaxFunctions(caller.PlanSlug):
                return FunctionProblem.PlanLimit($"The {caller.PlanSlug} plan allows {MaxFunctions(caller.PlanSlug)} functions per project.");
            case StorePage<FunctionRecord>:
                break;
            case StoreFailed failed:
                return FunctionProblem.Storage(failed);
        }

        var now = time.GetUtcNow();
        var record = new FunctionRecord(caller.ProjectId, name, request.Language!, request.Description, now, now, null, 0, []);
        return await store.PutAsync(FunctionStore.Functions, FunctionId(caller.ProjectId, name), new StoreKeys(caller.ProjectId, name), record, cancellationToken) switch
        {
            StoreWritten => record,
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
    }

    public async ValueTask<FunctionResult<IReadOnlyList<FunctionRecord>>> ListAsync(string projectId, bool includeDeleted, CancellationToken cancellationToken) =>
        await store.ListAllAsync<FunctionRecord>(FunctionStore.Functions, new StoreKeys(projectId), 5000, cancellationToken) switch
        {
            StorePage<FunctionRecord> page => page.Items.Where(record => includeDeleted || record.DeletedAt is null).OrderBy(static record => record.Name, StringComparer.Ordinal).ToList(),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };

    public async ValueTask<FunctionResult<FunctionRecord>> UpdateAsync(FunctionRecord record, Func<FunctionRecord, FunctionResult<FunctionRecord>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(change);
        using var held = await LockAsync(record.ProjectId, record.Name, cancellationToken);
        var current = await store.GetAsync<FunctionRecord>(FunctionStore.Functions, FunctionId(record.ProjectId, record.Name), cancellationToken) switch
        {
            FunctionRecord found => (FunctionResult<FunctionRecord>)found,
            StoreMissing => FunctionProblem.FunctionMissing(record.Name),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
        if (current is not FunctionRecord latest)
        {
            return current;
        }

        var changed = change(latest);
        if (changed is not FunctionRecord updated)
        {
            return changed;
        }

        updated = updated with { UpdatedAt = time.GetUtcNow() };
        var tag = updated.DeletedAt is null ? null : "deleted";
        return await store.PutAsync(FunctionStore.Functions, FunctionId(updated.ProjectId, updated.Name), new StoreKeys(updated.ProjectId, updated.Name, tag), updated, cancellationToken) switch
        {
            StoreWritten => updated,
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
    }

    public ValueTask<FunctionResult<FunctionRecord>> DeleteAsync(FunctionRecord record, CancellationToken cancellationToken) =>
        UpdateAsync(record, current => current.DeletedAt is null
            ? current with { DeletedAt = time.GetUtcNow() }
            : FunctionProblem.FunctionMissing(current.Name), cancellationToken);

    public ValueTask<FunctionResult<FunctionRecord>> RestoreAsync(FunctionRecord record, CancellationToken cancellationToken) =>
        UpdateAsync(record, current => current.DeletedAt switch
        {
            null => FunctionProblem.Conflict("conflict", $"The function {current.Name} is not deleted."),
            { } deleted when deleted + RestoreWindow < time.GetUtcNow() => FunctionProblem.FunctionMissing(current.Name),
            _ => current with { DeletedAt = null },
        }, cancellationToken);

    public async ValueTask<FunctionResult<IReadOnlyList<VersionRecord>>> VersionsAsync(FunctionRecord function, CancellationToken cancellationToken) =>
        await store.ListAllAsync<VersionRecord>(FunctionStore.Versions, new StoreKeys(function.ProjectId, function.Name), RetainedVersions * 3, cancellationToken) switch
        {
            StorePage<VersionRecord> page => page.Items.OrderByDescending(static version => version.Number).ToList(),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };

    public async ValueTask<FunctionResult<VersionRecord>> VersionAsync(FunctionRecord function, string version, CancellationToken cancellationToken)
    {
        if (int.TryParse(version, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            return await VersionsAsync(function, cancellationToken) switch
            {
                IReadOnlyList<VersionRecord> all => FunctionProblem.Invalid(all.Where(item => item.Number == number).Select(static item => item.Id).ToList() is { Count: > 0 } ids
                    ? $"Name the version by its id, not its number: version {number} is {string.Join(" or ", ids)}."
                    : $"Name the version by its id, not its number; there is no version {number}."),
                FunctionProblem problem => problem,
            };
        }

        return await store.GetAsync<VersionRecord>(FunctionStore.Versions, version, cancellationToken) switch
        {
            VersionRecord found when found.ProjectId == function.ProjectId && found.Function == function.Name => found,
            VersionRecord => FunctionProblem.VersionMissing(version),
            StoreMissing => FunctionProblem.VersionMissing(version),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
    }

    public async ValueTask<FunctionResult<VersionRecord>> UploadAsync(FunctionRecord function, FunctionCaller caller, UploadForm form, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(form);
        var language = FunctionNames.Language(function.Language) ?? FunctionLanguage.JavaScript;
        var diagnostics = new List<DiagnosticRecord>();
        var manifestJson = ManifestDocument(form.Manifest.Span, diagnostics);
        var handlers = new List<HandlerRecord>();
        var secrets = new List<string>();
        switch (ManifestReader.Read(form.Manifest.Span))
        {
            case FunctionManifest manifest:
                handlers.AddRange(manifest.Handlers.Select(HandlerOf));
                secrets.AddRange(manifest.Secrets);
                CheckManifest(manifest, manifestJson, language, diagnostics);
                break;
            case ManifestInvalid invalid:
                diagnostics.Add(new DiagnosticRecord("error", "invalid_artifact", invalid.Message, "manifest.json"));
                break;
        }

        CheckTriggers(handlers, diagnostics);
        var artifact = FunctionArtifacts.ToArtifact(language, form.Parts, [.. handlers.Select(static handler => handler.Name)]);
        var versionId = Ulid.NewUlid(time.GetUtcNow()).ToString();
        var saved = await SavePartsAsync(function, versionId, form, cancellationToken);
        if (saved is StoreFailed failed)
        {
            _ = await artifacts.DeleteVersionAsync(function.ProjectId, function.Name, versionId, CancellationToken.None);
            return FunctionProblem.Storage(failed);
        }

        var stored = await StoreVersionAsync(function, caller, form, versionId, manifestJson, artifact, diagnostics, handlers, secrets, cancellationToken);
        if (stored is FunctionProblem)
        {
            _ = await artifacts.DeleteVersionAsync(function.ProjectId, function.Name, versionId, CancellationToken.None);
        }

        return stored;
    }

    private async ValueTask<StoreWriteOutcome> SavePartsAsync(FunctionRecord function, string versionId, UploadForm form, CancellationToken cancellationToken)
    {
        if (await artifacts.SaveAsync(function.ProjectId, function.Name, versionId, FunctionArtifacts.ManifestPath, form.Manifest, cancellationToken) is StoreFailed manifestFailed)
        {
            return manifestFailed;
        }

        if (form.Sources is { } sources
            && await artifacts.SaveAsync(function.ProjectId, function.Name, versionId, FunctionArtifacts.SourcesPath, sources.Bytes, cancellationToken) is StoreFailed sourcesFailed)
        {
            return sourcesFailed;
        }

        foreach (var part in form.Parts)
        {
            if (await artifacts.SaveAsync(function.ProjectId, function.Name, versionId, FunctionArtifacts.BuildPath(part.Name), part.Bytes, cancellationToken) is StoreFailed failed)
            {
                return failed;
            }
        }

        return new StoreWritten();
    }

    private static void CheckTriggers(List<HandlerRecord> handlers, List<DiagnosticRecord> diagnostics)
    {
        foreach (var handler in handlers)
        {
            switch (handler.Trigger)
            {
                case "call":
                    break;
                case "queue":
                    if (handler.Queue?.Split('/') is not [var database, var queue] || !Identifiers.IsValidName(database) || !QueueNames.IsValid(queue))
                    {
                        diagnostics.Add(new DiagnosticRecord("error", "invalid_artifact", $"The handler {handler.Name} must name a native queue as database/queue.", "manifest.json"));
                    }

                    break;
                case "schedule":
                    if (!CronSchedule.TryParse(handler.Cron, handler.TimeZone, out _, out var cronError))
                    {
                        diagnostics.Add(new DiagnosticRecord("error", "invalid_artifact", $"The handler {handler.Name} has an invalid schedule: {cronError}", "manifest.json"));
                    }

                    break;
                case "http":
                    if (string.IsNullOrEmpty(handler.Path) || handler.Path[0] != '/' || handler.Path.Contains("..", StringComparison.Ordinal) || handler.Path.Any(static c => c is '\r' or '\n' or '\0'))
                    {
                        diagnostics.Add(new DiagnosticRecord("error", "invalid_artifact", $"The handler {handler.Name} has an invalid http path.", "manifest.json"));
                    }

                    break;
                default:
                    diagnostics.Add(new DiagnosticRecord("error", "trigger_unsupported", $"The handler {handler.Name} uses the trigger {handler.Trigger}; this server supports call, queue, schedule, and http handlers.", "manifest.json"));
                    break;
            }
        }
    }

    private async ValueTask<FunctionResult<VersionRecord>> StoreVersionAsync(
        FunctionRecord function,
        FunctionCaller caller,
        UploadForm form,
        string versionId,
        JsonElement manifestJson,
        FunctionArtifact artifact,
        List<DiagnosticRecord> diagnostics,
        List<HandlerRecord> handlers,
        List<string> secrets,
        CancellationToken cancellationToken)
    {
        using var held = await LockAsync(function.ProjectId, function.Name, cancellationToken);
        var latest = await store.GetAsync<FunctionRecord>(FunctionStore.Functions, FunctionId(function.ProjectId, function.Name), cancellationToken) switch
        {
            FunctionRecord { DeletedAt: null } found => (FunctionResult<FunctionRecord>)found,
            FunctionRecord or StoreMissing => FunctionProblem.FunctionMissing(function.Name),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
        if (latest is not FunctionRecord current)
        {
            return latest is FunctionProblem problem ? problem : FunctionProblem.FunctionMissing(function.Name);
        }

        var now = time.GetUtcNow();
        var number = current.LastVersion + 1;
        var rejected = diagnostics.Any(static diagnostic => diagnostic.Severity == "error");
        var version = new VersionRecord(
            versionId,
            function.ProjectId,
            function.Name,
            number,
            rejected ? "rejected" : "preparing",
            function.Language,
            now,
            caller.Creator,
            form.Message,
            form.Parts.Sum(static part => (long)part.Bytes.Length) + (form.Sources?.Bytes.Length ?? 0),
            Origin(manifestJson),
            form.Sources is not null,
            manifestJson,
            [.. form.Parts.Select(static part => new PartRecord(part.Name, part.Role, part.Bytes.Length, part.Sha256, part.MediaType))],
            Build(manifestJson, form.Parts, form.Sources, now),
            diagnostics,
            handlers,
            secrets,
            artifact.Sha256,
            form.Sources?.Sha256,
            form.Sources?.Bytes.Length ?? 0,
            null,
            0);
        if (await PutVersionAsync(version, cancellationToken) is StoreFailed versionFailed)
        {
            return FunctionProblem.Storage(versionFailed);
        }

        if (await store.PutAsync(FunctionStore.Functions, FunctionId(current.ProjectId, current.Name), new StoreKeys(current.ProjectId, current.Name), current with { LastVersion = number, UpdatedAt = now }, cancellationToken) is StoreFailed functionFailed)
        {
            return FunctionProblem.Storage(functionFailed);
        }

        held.Dispose();
        if (rejected)
        {
            return version;
        }

        var prepared = await preparation.CheckAsync(version, artifact, cancellationToken);
        await PruneAsync(current, cancellationToken);
        return prepared;
    }

    public ValueTask<StoreWriteOutcome> PutVersionAsync(VersionRecord version, CancellationToken cancellationToken) =>
        store.PutAsync(FunctionStore.Versions, version.Id, new StoreKeys(version.ProjectId, version.Function, version.State), version, cancellationToken);

    public async ValueTask<FunctionResult<ReadOnlyMemory<byte>>> SourcesAsync(VersionRecord version, CancellationToken cancellationToken)
    {
        if (version.SourcesSha256 is not { } sha)
        {
            return FunctionProblem.NotFound("not_found", "This version was uploaded without its sources; deploy with ts functions deploy --with-source to keep them.");
        }

        return await artifacts.LoadBlobAsync(version.ProjectId, version.Function, version.Id, FunctionArtifacts.SourcesPath, sha, version.SourcesBytes, cancellationToken) switch
        {
            byte[] bytes => (ReadOnlyMemory<byte>)bytes,
            StoreMissing => FunctionProblem.NotFound("not_found", "The sources of this version have not reached this server yet."),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
    }

    public async ValueTask PurgeAsync(FunctionRecord function, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(function);
        if (await VersionsAsync(function, cancellationToken) is IReadOnlyList<VersionRecord> versions)
        {
            foreach (var version in versions)
            {
                _ = await store.DeleteAsync(FunctionStore.Versions, version.Id, cancellationToken);
            }
        }

        _ = await artifacts.PurgeAsync(function.ProjectId, function.Name, cancellationToken);

        if (await store.ListAllAsync<DeploymentRecord>(FunctionStore.Deployments, new StoreKeys(function.ProjectId, function.Name), 100, cancellationToken) is StorePage<DeploymentRecord> deployments)
        {
            foreach (var deployment in deployments.Items)
            {
                _ = await store.DeleteAsync(FunctionStore.Deployments, FunctionStore.Id(function.ProjectId, function.Name, deployment.Environment), cancellationToken);
            }
        }

        await history.PurgeAsync(function.ProjectId, function.Name, cancellationToken);
        _ = await store.DeleteAsync(FunctionStore.Functions, FunctionId(function.ProjectId, function.Name), cancellationToken);
    }

    public async ValueTask<FunctionResult<VersionRecord>> DeleteVersionAsync(FunctionRecord function, string versionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(function);
        using var held = await LockAsync(function.ProjectId, function.Name, cancellationToken);
        var found = await VersionAsync(function, versionId, cancellationToken);
        if (found is not VersionRecord target)
        {
            return FunctionProblem.Of(found);
        }

        if (await store.ListAllAsync<DeploymentRecord>(FunctionStore.Deployments, new StoreKeys(function.ProjectId, function.Name), 100, cancellationToken) is not StorePage<DeploymentRecord> deployments)
        {
            return FunctionProblem.Storage(new StoreFailed("deployments could not be read"));
        }

        foreach (var deployment in deployments.Items)
        {
            if (deployment.ActiveVersionId == target.Id || deployment.Candidate?.VersionId == target.Id)
            {
                return FunctionProblem.Conflict("conflict", $"Version {target.Number} is in use in {deployment.Environment}; activate another version before deleting it.");
            }
        }

        if (await artifacts.DeleteVersionAsync(function.ProjectId, function.Name, target.Id, cancellationToken) is StoreFailed failed)
        {
            return FunctionProblem.Storage(failed);
        }

        if (await store.DeleteAsync(FunctionStore.Versions, target.Id, cancellationToken) is StoreFailed deleteFailed)
        {
            return FunctionProblem.Storage(deleteFailed);
        }

        preparation.Forget(target.Id);
        return target;
    }

    private async ValueTask PruneAsync(FunctionRecord function, CancellationToken cancellationToken)
    {
        if (await VersionsAsync(function, cancellationToken) is not IReadOnlyList<VersionRecord> versions || versions.Count <= MaxRejectedVersions)
        {
            return;
        }

        var pinned = new HashSet<string>(StringComparer.Ordinal);
        if (await store.ListAllAsync<DeploymentRecord>(FunctionStore.Deployments, new StoreKeys(function.ProjectId, function.Name), 100, cancellationToken) is StorePage<DeploymentRecord> deployments)
        {
            foreach (var deployment in deployments.Items)
            {
                if (deployment.ActiveVersionId is { } active)
                {
                    _ = pinned.Add(active);
                }

                if (deployment.Candidate is { } candidate)
                {
                    _ = pinned.Add(candidate.VersionId);
                }
            }
        }
        else
        {
            return;
        }

        var cutoff = time.GetUtcNow() - RetainedAge;
        var rejectedKeep = 0;
        var nonRejected = 0;
        var removed = new List<VersionRecord>();
        foreach (var version in versions)
        {
            if (pinned.Contains(version.Id))
            {
                continue;
            }

            if (version.State == "rejected")
            {
                if (++rejectedKeep > MaxRejectedVersions)
                {
                    removed.Add(version);
                }

                continue;
            }

            nonRejected++;
            if (nonRejected > MaxRetainedVersions || (nonRejected > RetainedVersions && version.CreatedAt < cutoff))
            {
                removed.Add(version);
            }
        }

        foreach (var old in removed)
        {
            if (await artifacts.DeleteVersionAsync(function.ProjectId, function.Name, old.Id, cancellationToken) is StoreWritten)
            {
                _ = await store.DeleteAsync(FunctionStore.Versions, old.Id, cancellationToken);
                preparation.Forget(old.Id);
            }
        }
    }

    private static HandlerRecord HandlerOf(FunctionHandler handler) => handler.Trigger switch
    {
        CallTrigger call => new HandlerRecord(handler.Name, "call", AccessName(call.Access, false), null, null),
        HttpTrigger http => new HandlerRecord(handler.Name, "http", AccessName(http.Access, true), http.Path, http.Methods),
        ScheduleTrigger schedule => new HandlerRecord(
            handler.Name,
            "schedule",
            "private",
            null,
            null,
            Cron: schedule.Cron,
            TimeZone: schedule.TimeZone,
            Overlap: schedule.Overlap.ToString().ToLowerInvariant(),
            CatchUp: schedule.CatchUp.ToString().ToLowerInvariant()),
        ChangeTrigger => new HandlerRecord(handler.Name, "change", "private", null, null),
        QueueTrigger queue => new HandlerRecord(handler.Name, "queue", "private", null, null, queue.Queue, queue.Concurrency, queue.BatchSize),
        JobTrigger => new HandlerRecord(handler.Name, "job", "private", null, null),
    };

    private static string AccessName(HandlerAccess access, bool http) => access switch
    {
        HandlerAccess.ApiKey => http ? "api_key" : "private",
        HandlerAccess.SignedIn => "signed_in",
        HandlerAccess.Public => "public",
        _ => throw new ArgumentOutOfRangeException(nameof(access)),
    };

    private static JsonElement ManifestDocument(ReadOnlySpan<byte> json, List<DiagnosticRecord> diagnostics)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            return document.RootElement.Clone();
        }
        catch (JsonException error)
        {
            diagnostics.Add(new DiagnosticRecord("error", "invalid_artifact", "manifest.json is not valid JSON: " + error.Message, "manifest.json"));
            return JsonSerializer.SerializeToElement(new Dictionary<string, string>(), FunctionsJson.Options);
        }
    }

    private static void CheckManifest(FunctionManifest manifest, JsonElement json, FunctionLanguage language, List<DiagnosticRecord> diagnostics)
    {
        if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("language", out var declared)
            && declared.ValueKind == JsonValueKind.String && FunctionNames.Language(declared.GetString()) != language)
        {
            diagnostics.Add(new DiagnosticRecord("error", "manifest_mismatch", $"manifest.json declares the language {declared.GetString()}, but the function is {FunctionNames.Language(language)}", "manifest.json"));
        }

        if (manifest.Handlers.Count == 0)
        {
            diagnostics.Add(new DiagnosticRecord("error", "invalid_artifact", "the manifest declares no handlers", "manifest.json"));
        }

        if (manifest.Handlers.Count > 50)
        {
            diagnostics.Add(new DiagnosticRecord("error", "invalid_artifact", "a function has at most 50 handlers", "manifest.json"));
        }

        foreach (var secret in manifest.Secrets.Where(static name => !FunctionNames.IsSecret(name)))
        {
            diagnostics.Add(new DiagnosticRecord("error", "invalid_artifact", $"the secret name {secret} must match ^[A-Z_][A-Z0-9_]{{0,63}}$", "manifest.json"));
        }
    }

    private static string Origin(JsonElement manifest) =>
        manifest.ValueKind == JsonValueKind.Object && manifest.TryGetProperty("build", out var build) && build.ValueKind == JsonValueKind.Object
            && build.TryGetProperty("origin", out var origin) && origin.GetString() is "console" ? "console" : "cli";

    private static BuildRecordInfo Build(JsonElement manifest, IReadOnlyList<UploadedPart> parts, UploadedPart? sources, DateTimeOffset now)
    {
        var toolchain = new Dictionary<string, string>(StringComparer.Ordinal);
        string? cli = null;
        var input = sources?.Sha256 ?? string.Empty;
        var builtAt = now;
        if (manifest.ValueKind == JsonValueKind.Object && manifest.TryGetProperty("build", out var build) && build.ValueKind == JsonValueKind.Object)
        {
            if (build.TryGetProperty("toolchain", out var tools) && tools.ValueKind == JsonValueKind.Object)
            {
                foreach (var tool in tools.EnumerateObject().Take(32))
                {
                    if (tool.Value.ValueKind == JsonValueKind.String && tool.Name.Length <= 64)
                    {
                        toolchain[tool.Name] = tool.Value.GetString()![..Math.Min(64, tool.Value.GetString()!.Length)];
                    }
                }
            }

            cli = build.TryGetProperty("cliVersion", out var version) && version.ValueKind == JsonValueKind.String ? version.GetString() : null;
            input = build.TryGetProperty("inputDigest", out var digest) && digest.ValueKind == JsonValueKind.String ? digest.GetString()! : input;
            builtAt = build.TryGetProperty("builtAt", out var at) && at.TryGetDateTimeOffset(out var parsed) ? parsed : now;
        }

        var output = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join('\n', parts.OrderBy(static part => part.Name, StringComparer.Ordinal).Select(static part => part.Name + ":" + part.Sha256)))));
        return new BuildRecordInfo(Origin(manifest), toolchain, input, output, builtAt, cli);
    }

    private async ValueTask<Held> LockAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        SemaphoreSlim semaphore;
        lock (gate)
        {
            var key = projectId + "/" + name;
            if (!functionLocks.TryGetValue(key, out semaphore!))
            {
                semaphore = new SemaphoreSlim(1, 1);
                functionLocks[key] = semaphore;
            }
        }

        await semaphore.WaitAsync(cancellationToken);
        return new Held(semaphore);
    }

    private sealed class Held(SemaphoreSlim semaphore) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                _ = semaphore.Release();
            }
        }
    }
}
