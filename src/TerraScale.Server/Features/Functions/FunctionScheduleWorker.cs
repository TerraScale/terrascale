using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using NATS.Net;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Functions.Capacity;
using TerraScale.Functions.Hosting;
using TerraScale.Functions.Model;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Functions.Api;
using TerraScale.Server.Features.Functions.History;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions;

public sealed record ScheduleClaimRecord(string ProjectId, string BindingId, long LastMinuteUtc, string ClaimedBy, DateTimeOffset ClaimedAt);

public sealed record ScheduleClaimRequest(string Op, string ProjectId, string BindingId, long MinuteUtc, string Node);

public sealed record ScheduleClaimResponse(bool Won, string? ClaimedBy = null);

public sealed class FunctionScheduleClaimService(
    FunctionStore store,
    ServerConfig server,
    PeerDiscovery discovery,
    HistoryPeerClient peerClient,
    TimeProvider time,
    INatsConnection? nats = null) : IDisposable
{
    public const string PeerPath = "internal/functions/schedule-claim";
    private const string BucketName = "TS_FN_SCHEDULES";

    private readonly SemaphoreSlim[] gates = [.. Enumerable.Range(0, 32).Select(static _ => new SemaphoreSlim(1, 1))];
    private readonly SemaphoreSlim bucketGate = new(1, 1);
    private INatsKVStore? bucket;
    private readonly int replicas = server.IsProduction || Environment.GetEnvironmentVariable("TS_NATS_REPLICAS") == "3" ? 3 : 1;

    public void Dispose()
    {
        bucketGate.Dispose();
        foreach (var gate in gates)
        {
            gate.Dispose();
        }
    }

    public async ValueTask<bool> TryClaimAsync(string projectId, string bindingId, long minuteUtc, CancellationToken cancellationToken)
    {
        if (nats is not null)
        {
            return await TryClaimNatsAsync(bindingId, minuteUtc, cancellationToken).ConfigureAwait(false);
        }

        return await TryClaimPeersAsync(projectId, bindingId, minuteUtc, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<ScheduleClaimResponse> ServeAsync(ScheduleClaimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = ClaimId(request.BindingId);
        var gate = gates[(uint)StringComparer.Ordinal.GetHashCode(id) % (uint)gates.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = await store.GetAsync<ScheduleClaimRecord>(FunctionStore.Schedules, id, cancellationToken).ConfigureAwait(false);
            if (existing is StoreFailed)
            {
                return new ScheduleClaimResponse(false);
            }

            if (request.Op == "record")
            {
                if (existing is ScheduleClaimRecord current && current.LastMinuteUtc >= request.MinuteUtc)
                {
                    return new ScheduleClaimResponse(false, current.ClaimedBy);
                }

                var recorded = new ScheduleClaimRecord(request.ProjectId, request.BindingId, request.MinuteUtc, request.Node, time.GetUtcNow());
                return await store.PutAsync(FunctionStore.Schedules, id, new StoreKeys(request.ProjectId, Tag: "schedule"), recorded, cancellationToken).ConfigureAwait(false) is StoreWritten
                    ? new ScheduleClaimResponse(true, request.Node)
                    : new ScheduleClaimResponse(false);
            }

            if (existing is ScheduleClaimRecord seen && seen.LastMinuteUtc >= request.MinuteUtc)
            {
                return new ScheduleClaimResponse(false, seen.ClaimedBy);
            }

            var claimed = new ScheduleClaimRecord(request.ProjectId, request.BindingId, request.MinuteUtc, request.Node, time.GetUtcNow());
            return await store.PutAsync(FunctionStore.Schedules, id, new StoreKeys(request.ProjectId, Tag: "schedule"), claimed, cancellationToken).ConfigureAwait(false) is StoreWritten
                ? new ScheduleClaimResponse(true, request.Node)
                : new ScheduleClaimResponse(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<bool> TryClaimNatsAsync(string bindingId, long minuteUtc, CancellationToken cancellationToken)
    {
        var kv = await EnsureBucketAsync(cancellationToken).ConfigureAwait(false);
        if (kv is null)
        {
            return false;
        }

        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{bindingId}:{minuteUtc}")))[..40];
        var payload = Encoding.UTF8.GetBytes(server.Node);
        try
        {
            var created = await kv.TryCreateAsync(key, payload, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!created.Success && created.Error is not NatsKVCreateException)
            {
                Volatile.Write(ref bucket, null);
            }

            return created.Success;
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            Volatile.Write(ref bucket, null);
            throw;
        }
    }

    private async ValueTask<INatsKVStore?> EnsureBucketAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref bucket) is { } existing)
        {
            return existing;
        }

        await bucketGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (bucket is not null)
            {
                return bucket;
            }

            var kv = nats!.CreateKeyValueStoreContext();
            try
            {
                bucket = await kv.CreateStoreAsync(new NatsKVConfig(BucketName) { NumberOfReplicas = replicas, MaxAge = TimeSpan.FromHours(24) }, cancellationToken).ConfigureAwait(false);
            }
            catch (NatsJSApiException ex) when (ex.Error.Code is 400 or 409)
            {
                bucket = await kv.GetStoreAsync(BucketName, cancellationToken).ConfigureAwait(false);
            }

            return bucket;
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            bucketGate.Release();
        }
    }

    private async ValueTask<bool> TryClaimPeersAsync(string projectId, string bindingId, long minuteUtc, CancellationToken cancellationToken)
    {
        var allPeers = discovery.GetPeers();
        var ordered = allPeers
            .Where(peer => discovery.IsReachable(peer.Node))
            .Select(static peer => peer.Node)
            .Append(server.Node)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var totalNodes = allPeers.Select(static peer => peer.Node).Append(server.Node).Distinct(StringComparer.Ordinal).Count();
        if (totalNodes >= 3 && ordered.Count * 2 <= totalNodes)
        {
            return false;
        }

        var claimReq = new ScheduleClaimRequest("claim", projectId, bindingId, minuteUtc, server.Node);
        var authorityNode = ordered[0];
        var primary = await AskAsync(authorityNode, claimReq, cancellationToken).ConfigureAwait(false);
        if (primary is not { Won: true })
        {
            return false;
        }

        if (ordered.Count > 1)
        {
            var recordReq = claimReq with { Op = "record" };
            var secondary = await AskAsync(ordered[1], recordReq, cancellationToken).ConfigureAwait(false);
            if (secondary is { Won: false } && !string.Equals(secondary.ClaimedBy, server.Node, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask<ScheduleClaimResponse?> AskAsync(string node, ScheduleClaimRequest request, CancellationToken cancellationToken)
    {
        if (string.Equals(node, server.Node, StringComparison.Ordinal))
        {
            return await ServeAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return discovery.Find(node) is { } peer
            && await peerClient.SendAsync<ScheduleClaimRequest, ScheduleClaimResponse>(peer, PeerPath, request, cancellationToken).ConfigureAwait(false) is ScheduleClaimResponse reply
                ? reply
                : null;
    }

    private static string ClaimId(string bindingId) =>
        "sch_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bindingId)))[..36];
}

public sealed class FunctionSchedulePeerEndpoint(PeerAuth peerAuth, FunctionScheduleClaimService claims) : Endpoint<ScheduleClaimRequest, IResult>
{
    public override void Configure()
    {
        Post("/" + FunctionScheduleClaimService.PeerPath);
        AuthenticateInHandler();
        Tags("Functions");
        Metadata(new ExcludeFromDescriptionAttribute(), FunctionsRoute.Instance);
        Produces<ScheduleClaimResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(ScheduleClaimRequest req, CancellationToken cancellationToken) =>
        peerAuth.Verify(HttpContext) switch
        {
            PeerUnauthorized denied => PeerAuth.UnauthorizedResult(denied),
            PeerRefused refused => PeerAuth.RefusedResult(refused),
            PeerAuthorized => await ServeAsync(req, cancellationToken),
        };

    private async ValueTask<IResult> ServeAsync(ScheduleClaimRequest? req, CancellationToken cancellationToken)
    {
        if (req is null || req.Op is not ("claim" or "record") || string.IsNullOrEmpty(req.ProjectId) || string.IsNullOrEmpty(req.BindingId) || string.IsNullOrEmpty(req.Node))
        {
            return PeerAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "Invalid schedule claim request.");
        }

        return Results.Json(await claims.ServeAsync(req, cancellationToken).ConfigureAwait(false), ServerJson.Options);
    }
}

public sealed partial class FunctionScheduleWorker(
    FunctionsSettings settings,
    FunctionsKillSwitch killSwitch,
    FunctionStore store,
    FunctionService functions,
    FunctionDeployments deployments,
    FunctionInvoker invoker,
    FunctionScheduleClaimService claims,
    SystemStore system,
    FeatureGateStore features,
    BillingStore billing,
    PeerDiscovery discovery,
    ServerConfig server,
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<FunctionScheduleWorker> logger) : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, Binding> bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> lastMinuteSeen = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> running = new(StringComparer.Ordinal);
    private readonly List<Task> inFlight = [];
    private readonly CancellationTokenSource work = new();
    private DateTimeOffset nextReconcile = DateTimeOffset.MinValue;
    private long lastTickMinute;

    private sealed record Binding(
        string Id,
        string ProjectId,
        string OwnerId,
        string Function,
        string Environment,
        string Handler,
        CronSchedule Schedule,
        string Overlap,
        IReadOnlyList<string> EligibleRegions);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Enabled)
        {
            return;
        }

        lastTickMinute = MinuteEpoch(time.GetUtcNow());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        stoppingToken = stop.Token;
        using var timer = new PeriodicTimer(TickInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                inFlight.RemoveAll(static task => task.IsCompleted);
                if (killSwitch.IsActive())
                {
                    lastMinuteSeen.Clear();
                    continue;
                }

                var now = time.GetUtcNow();
                if (now >= nextReconcile)
                {
                    nextReconcile = now + ReconcileInterval;
                    try
                    {
                        await ReconcileAsync(stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        LogReconcileFault(logger, error.GetType().Name);
                    }
                }

                var currentMinute = MinuteEpoch(now);
                if (currentMinute != lastTickMinute)
                {
                    lastTickMinute = currentMinute;
                    await FireDueAsync(currentMinute, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            var started = Task.WhenAll(inFlight);
            await Task.WhenAny(started, Task.Delay(FunctionQueueWorker.StopGrace, time, CancellationToken.None)).ConfigureAwait(false);
            await work.CancelAsync().ConfigureAwait(false);
            try
            {
                await started.WaitAsync(TimeSpan.FromSeconds(2), time, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException)
            {
            }
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        work.Dispose();
    }

    private async Task ReconcileAsync(CancellationToken ct)
    {
        var active = new Dictionary<string, Binding>(StringComparer.Ordinal);
        var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
        var allowed = new Dictionary<string, bool>(StringComparer.Ordinal);
        var nowMinute = MinuteEpoch(time.GetUtcNow());
        string? cursor = null;
        do
        {
            var page = await store.ListPageAsync<DeploymentRecord>(FunctionStore.Deployments, 500, cursor, ct).ConfigureAwait(false);
            if (page is not StorePage<DeploymentRecord> list)
            {
                return;
            }

            foreach (var deployment in list.Items)
            {
                if (deployment.ActiveVersionId is null || deployment.TriggersPaused)
                {
                    continue;
                }

                if (!owners.TryGetValue(deployment.ProjectId, out var ownerId))
                {
                    ownerId = await system.GetProjectAsync(deployment.ProjectId, ct).ConfigureAwait(false) is ProjectInfo project ? project.OwnerId : null;
                    owners[deployment.ProjectId] = ownerId;
                }

                if (ownerId is null)
                {
                    continue;
                }

                if (!allowed.TryGetValue(ownerId, out var gateOn))
                {
                    gateOn = await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, ownerId, ct).ConfigureAwait(false) is PlatformFeatureEnabled;
                    allowed[ownerId] = gateOn;
                }

                if (!gateOn)
                {
                    continue;
                }

                if (await functions.FindAsync(deployment.ProjectId, deployment.Function, false, ct).ConfigureAwait(false) is not FunctionRecord fn)
                {
                    continue;
                }

                if (await functions.VersionAsync(fn, deployment.ActiveVersionId, ct).ConfigureAwait(false) is not VersionRecord { State: "ready" } version)
                {
                    continue;
                }

                var handlers = version.Handlers.Where(h => h.Trigger == "schedule" && !deployment.PausedTriggers.Contains(h.Name, StringComparer.Ordinal)).ToList();
                if (handlers.Count == 0)
                {
                    continue;
                }

                if (await deployments.EnvironmentAsync(deployment.ProjectId, deployment.Environment, ct).ConfigureAwait(false) is not EnvironmentRecord env)
                {
                    continue;
                }

                var (eligible, regions) = await EligibleRegionsAsync(fn, env, ct).ConfigureAwait(false);
                if (!eligible)
                {
                    continue;
                }

                foreach (var handler in handlers)
                {
                    if (!CronSchedule.TryParse(handler.Cron, handler.TimeZone, out var parsed, out _) || parsed is null)
                    {
                        continue;
                    }

                    var id = $"{deployment.ProjectId}/{deployment.Function}/{deployment.Environment}/{handler.Name}";
                    active[id] = new Binding(id, deployment.ProjectId, ownerId, deployment.Function, deployment.Environment, handler.Name, parsed, handler.Overlap ?? "skip", regions);
                    _ = lastMinuteSeen.TryAdd(id, nowMinute);
                }
            }

            cursor = list.NextCursor;
        }
        while (cursor is not null);

        foreach (var removed in bindings.Keys.Where(id => !active.ContainsKey(id)).ToArray())
        {
            _ = bindings.Remove(removed);
            _ = lastMinuteSeen.Remove(removed);
        }

        foreach (var (id, binding) in active)
        {
            bindings[id] = binding;
        }
    }

    private async ValueTask<(bool Eligible, IReadOnlyList<string> Regions)> EligibleRegionsAsync(FunctionRecord fn, EnvironmentRecord env, CancellationToken ct)
    {
        var names = fn.Grants
            .Where(static grant => grant.Kind is "database" or "queue")
            .Select(static grant => grant.Name.Split('/')[0])
            .Select(logical => env.Databases.TryGetValue(logical, out var mapped) ? mapped : logical)
            .Where(name => !PlatformIdentity.IsProtectedDatabase(fn.ProjectId, name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (names.Count == 0)
        {
            return (true, []);
        }

        List<string>? shared = null;
        foreach (var name in names)
        {
            if (await system.GetDatabaseByNameAsync(fn.ProjectId, name, ct).ConfigureAwait(false) is not DatabaseInfo db)
            {
                continue;
            }

            shared = shared is null
                ? [.. db.Regions]
                : [.. shared.Intersect(db.Regions, StringComparer.OrdinalIgnoreCase)];
        }

        if (shared is null)
        {
            return (true, []);
        }

        return (shared.Count > 0 && DatabaseRegions.AllowsRegion(shared, server.Region), shared);
    }

    private async Task FireDueAsync(long minuteUtc, CancellationToken ct)
    {
        var scheduledAt = DateTimeOffset.FromUnixTimeSeconds(minuteUtc * 60);
        foreach (var binding in bindings.Values.ToArray())
        {
            if (lastMinuteSeen.TryGetValue(binding.Id, out var seen) && seen >= minuteUtc)
            {
                continue;
            }

            lastMinuteSeen[binding.Id] = minuteUtc;
            if (!binding.Schedule.IsDueAtMinute(scheduledAt))
            {
                continue;
            }

            var stagger = StaggerFor(binding.Id, binding.EligibleRegions);
            inFlight.Add(Task.Run(() => RunScheduledAsync(binding, scheduledAt, minuteUtc, stagger, ct), CancellationToken.None));
        }

        await Task.CompletedTask;
    }

    private TimeSpan StaggerFor(string bindingId, IReadOnlyList<string> eligibleRegions)
    {
        var candidates = discovery.GetPeers()
            .Where(peer => discovery.IsReachable(peer.Node) && (eligibleRegions.Count == 0 || DatabaseRegions.AllowsRegion(eligibleRegions, peer.Region)))
            .Select(static peer => peer.Node)
            .Append(server.Node)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(node => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{bindingId}:{node}"))), StringComparer.Ordinal)
            .ToList();
        var rank = candidates.IndexOf(server.Node);
        return rank <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Min(rank * 1500, 15_000));
    }

    private async Task RunScheduledAsync(Binding binding, DateTimeOffset scheduledAt, long minuteUtc, TimeSpan stagger, CancellationToken ct)
    {
        try
        {
            if (stagger > TimeSpan.Zero)
            {
                await Task.Delay(stagger, time, ct).ConfigureAwait(false);
            }

            if (killSwitch.IsActive()
                || await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, binding.OwnerId, ct).ConfigureAwait(false) is not PlatformFeatureEnabled)
            {
                return;
            }

            if (binding.Overlap == "skip" && !running.TryAdd(binding.Id, 0))
            {
                return;
            }

            var held = binding.Overlap == "skip";
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!await claims.TryClaimAsync(binding.ProjectId, binding.Id, minuteUtc, work.Token).ConfigureAwait(false))
                {
                    return;
                }

                if (await billing.CheckMonthlyRequestQuotaAsync(binding.OwnerId, binding.ProjectId, work.Token).ConfigureAwait(false) is not QuotaAvailable)
                {
                    return;
                }

                if (services.GetService<FunctionsSupervisor>() is { } supervisor
                    && await supervisor.WaitReadyAsync(TimeSpan.FromSeconds(15), work.Token).ConfigureAwait(false))
                {
                    services.GetService<CapacityController>()?.RefreshNow();
                }

                var fireId = $"{binding.Function}-{binding.Handler}-{scheduledAt.UtcDateTime:yyyyMMddHHmm}";
                var scheduleEvent = new ScheduleEvent(binding.Schedule.Expression, scheduledAt, fireId);
                var eventJson = JsonSerializer.SerializeToElement(new { schedule = binding.Schedule.Expression, timezone = binding.Schedule.TimeZoneId, scheduledAt, fireId }, ServerJson.Options);
                _ = await invoker.InvokeAsync(
                    new InvokeRequest(
                        binding.ProjectId,
                        binding.OwnerId,
                        binding.Function,
                        binding.Handler,
                        binding.Environment,
                        "schedule",
                        scheduleEvent,
                        eventJson,
                        false,
                        null,
                        0,
                        "schedule:" + binding.Handler,
                        Lane: AdmissionLane.Background),
                    work.Token).ConfigureAwait(false);
            }
            finally
            {
                if (held)
                {
                    _ = running.TryRemove(binding.Id, out _);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            LogFireFault(logger, binding.Function, binding.Handler, error.GetType().Name);
        }
    }

    private static long MinuteEpoch(DateTimeOffset at) => at.ToUnixTimeSeconds() / 60;

    [LoggerMessage(EventId = 9431, Level = LogLevel.Warning, Message = "Function schedule reconcile failed with {Fault}")]
    private static partial void LogReconcileFault(ILogger logger, string fault);

    [LoggerMessage(EventId = 9432, Level = LogLevel.Warning, Message = "Function schedule {Function}.{Handler} failed with {Fault}")]
    private static partial void LogFireFault(ILogger logger, string function, string handler, string fault);
}
