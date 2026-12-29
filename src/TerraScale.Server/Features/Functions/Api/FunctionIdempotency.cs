using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Features.Functions.History;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public sealed record IdempotentAnswer(int Status, string ContentType, ReadOnlyMemory<byte> Body, IReadOnlyDictionary<string, string> Headers);

public sealed class IdempotencyClaim(string id, IdempotencyRecordInfo started, int retentionDays, Action release) : IDisposable
{
    private int released;

    public string Id { get; } = id;

    public IdempotencyRecordInfo Started { get; } = started;

    public List<string> Asked { get; } = [];

    public bool MayHaveRun { get; private set; }

    public void Running() => MayHaveRun = true;

    public void NothingRan() => MayHaveRun = false;

    public int RetentionDays { get; } = retentionDays;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
        {
            release();
        }
    }
}

public sealed record RunningCall(string Token, TaskCompletionSource Ended);

public sealed record IdempotencyNone;

public sealed record IdempotencyReplay(IdempotentAnswer Answer);

public readonly union IdempotencyStart(IdempotencyNone, IdempotencyClaim, IdempotencyReplay, FunctionProblem);

public sealed class FunctionIdempotency(FunctionStore store, ServerConfig server, PeerDiscovery peers, HistoryPeerClient client, TimeProvider time)
{
    public const string KeyHeader = "Idempotency-Key";
    public const string RetentionHeader = "Idempotency-Retention";
    public const string ReplayedHeader = "Idempotent-Replayed";
    public const int MaxKeyLength = 255;
    public const int MaxRetentionDays = 30;
    public const int MaxStoredBody = 1024 * 1024;
    public const int MaxPerProject = 1_000;
    public const int MaxPerServer = 5_000;
    public const long MaxBytesPerProject = 32L * 1024 * 1024;
    public const long MaxBytesPerServer = 128L * 1024 * 1024;
    public const string OutcomeUnknown = "function_outcome_unknown";
    public const string PeerPath = "internal/functions/idempotency";
    public const int Keepers = 2;
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan FullAnswerFor = TimeSpan.FromHours(24);

    private readonly ConcurrentDictionary<string, RunningCall> inFlight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim[] gates = [.. Enumerable.Range(0, 64).Select(static _ => new SemaphoreSlim(1, 1))];
    private readonly Lock countGate = new();
    private readonly Dictionary<string, (int Count, long Bytes)> projectUsage = new(StringComparer.Ordinal);
    private int totalCount;
    private long totalBytes;
    private bool usageLoaded;

    public static string Fingerprint(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));

    public async ValueTask<IdempotencyStart> BeginAsync(HttpContext context, string projectId, string fingerprint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var key = context.Request.Headers[KeyHeader].ToString();
        if (key.Length == 0)
        {
            return new IdempotencyNone();
        }

        if (key.Length > MaxKeyLength || key.Any(static c => c is < (char)0x21 or > (char)0x7e))
        {
            return FunctionProblem.Invalid($"{KeyHeader} is 1 to {MaxKeyLength} visible ASCII characters.");
        }

        var retention = 1;
        if (context.Request.Headers[RetentionHeader].ToString() is { Length: > 0 } days
            && (!int.TryParse(days, NumberStyles.None, CultureInfo.InvariantCulture, out retention) || retention is < 1 or > MaxRetentionDays))
        {
            return FunctionProblem.Invalid($"{RetentionHeader} is a whole number of days from 1 to {MaxRetentionDays}.");
        }

        var keyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..40];
        var id = FunctionStore.Id(projectId, keyHash);
        var mine = new RunningCall(Guid.NewGuid().ToString("N"), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        while (!inFlight.TryAdd(id, mine))
        {
            if (inFlight.TryGetValue(id, out var other))
            {
                await other.Ended.Task.WaitAsync(cancellationToken);
            }
        }

        var now = time.GetUtcNow();
        var started = new IdempotencyRecordInfo(projectId, keyHash, fingerprint, 0, null, string.Empty, new Dictionary<string, string>(), now, now, now.AddDays(retention), mine.Token, server.Node);
        var claim = new IdempotencyClaim(id, started, retention, () =>
        {
            inFlight.TryRemove(new KeyValuePair<string, RunningCall>(id, mine));
            mine.Ended.TrySetResult();
        });
        try
        {
            var outcome = await StartAsync(claim, cancellationToken);
            if (outcome is not IdempotencyClaim)
            {
                claim.Dispose();
            }

            return outcome;
        }
        catch
        {
            await AbandonAsync(claim);
            claim.Dispose();
            throw;
        }
    }

    private async ValueTask<IdempotencyStart> StartAsync(IdempotencyClaim claim, CancellationToken cancellationToken)
    {
        if (await store.GetAsync<IdempotencyRecordInfo>(FunctionStore.Idempotency, claim.Id, cancellationToken) is IdempotencyRecordInfo { RunningToken: null } known
            && known.ExpiresAt > time.GetUtcNow())
        {
            return Answered(claim, known);
        }

        if (await CheckCapacityAsync(claim.Started.ProjectId, cancellationToken) is { } full)
        {
            return full;
        }

        string? lost = null;
        while (true)
        {
            var (held, found) = await ClaimAsync(claim, cancellationToken);
            if (found is null)
            {
                return held ? claim : Unavailable();
            }

            if (found.RunningToken is not { } token || found.Fingerprint != claim.Started.Fingerprint)
            {
                return Answered(claim, found);
            }

            if (token == lost)
            {
                return new FunctionProblem(StatusCodes.Status502BadGateway, OutcomeUnknown, $"A call with this {KeyHeader} started and its answer is not known, so it may have had an effect. It was not run again; check its effects before you retry with a new key.");
            }

            if (await AskAsync(found.Server ?? server.Node, "running", found, cancellationToken) is { Done: true })
            {
                await Task.Delay(CheckInterval, time, cancellationToken);
            }
            else
            {
                lost = token;
            }
        }
    }

    private IdempotencyStart Answered(IdempotencyClaim claim, IdempotencyRecordInfo found) =>
        found.Fingerprint != claim.Started.Fingerprint
            ? new FunctionProblem(StatusCodes.Status422UnprocessableEntity, "idempotency_key_reused", $"This {KeyHeader} was used for a different request in the last {Math.Max(1, (int)(found.ExpiresAt - found.CreatedAt).TotalDays)} days; use a new key for a new request.")
            : new IdempotencyReplay(Answer(found, time.GetUtcNow()));

    private async ValueTask<(bool Held, IdempotencyRecordInfo? Found)> ClaimAsync(IdempotencyClaim claim, CancellationToken cancellationToken)
    {
        var held = 0;
        claim.Asked.Clear();
        foreach (var node in KeepersOf(claim.Id))
        {
            claim.Asked.Add(node);
            if (await AskAsync(node, "claim", claim.Started, cancellationToken) is not { } answer)
            {
                continue;
            }

            if (answer.Found is { } found)
            {
                claim.Asked.Remove(node);
                foreach (var asked in claim.Asked)
                {
                    _ = await AskAsync(asked, "save", found, CancellationToken.None);
                }

                claim.Asked.Clear();
                return (false, found);
            }

            if (++held == Keepers)
            {
                break;
            }
        }

        return (held > 0, null);
    }

    private IEnumerable<string> KeepersOf(string id) =>
        peers.GetPeers().Select(static peer => peer.Node).Where(peers.IsReachable).Append(server.Node).Distinct(StringComparer.Ordinal)
            .OrderBy(node => Fingerprint(id, node), StringComparer.Ordinal);

    private async ValueTask<IdempotencyPeerResponse?> AskAsync(string node, string op, IdempotencyRecordInfo record, CancellationToken cancellationToken)
    {
        if (node == server.Node)
        {
            return await ServeAsync(op, record, cancellationToken);
        }

        return peers.Find(node) is { } peer
            && await client.SendAsync<IdempotencyPeerRequest, IdempotencyPeerResponse>(peer, PeerPath, new IdempotencyPeerRequest(op, record), cancellationToken) is IdempotencyPeerResponse answer
                ? answer
                : null;
    }

    public async ValueTask<IdempotencyPeerResponse?> ServeAsync(string op, IdempotencyRecordInfo record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var id = FunctionStore.Id(record.ProjectId, record.Key);
        if (op == "running")
        {
            return new IdempotencyPeerResponse(inFlight.TryGetValue(id, out var current) && current.Token == record.RunningToken);
        }

        var gate = gates[(uint)StringComparer.Ordinal.GetHashCode(id) % (uint)gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (op == "save")
            {
                return await PutAsync(record, cancellationToken) ? new IdempotencyPeerResponse(true) : null;
            }

            var read = await store.GetAsync<IdempotencyRecordInfo>(FunctionStore.Idempotency, id, cancellationToken);
            if (read is StoreFailed)
            {
                return null;
            }

            var found = read is IdempotencyRecordInfo stored && stored.ExpiresAt > time.GetUtcNow() ? stored : null;
            var mine = found is not null && found.RunningToken == record.RunningToken;
            if (op == "abandon")
            {
                return !mine || await store.DeleteAsync(FunctionStore.Idempotency, id, cancellationToken) is StoreWritten ? new IdempotencyPeerResponse(true) : null;
            }

            if (found is not null && !mine)
            {
                return new IdempotencyPeerResponse(false, found);
            }

            return mine || await PutAsync(record, cancellationToken) ? new IdempotencyPeerResponse(true) : null;
        }
        finally
        {
            gate.Release();
        }
    }

    private static FunctionProblem Unavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "functions_unavailable", $"The {KeyHeader} record could not be read or written right now; nothing was run.", TimeSpan.FromSeconds(2));

    private async ValueTask<bool> PutAsync(IdempotencyRecordInfo record, CancellationToken cancellationToken)
    {
        var wrote = await store.PutAsync(FunctionStore.Idempotency, FunctionStore.Id(record.ProjectId, record.Key), new StoreKeys(record.ProjectId, null, ExpiryTag(record.ExpiresAt)), record, cancellationToken) is StoreWritten;
        if (wrote)
        {
            TrackStored(record);
        }

        return wrote;
    }

    private static long BodySize(IdempotencyRecordInfo record) => record.Body?.Length ?? 0;

    private async ValueTask<FunctionProblem?> CheckCapacityAsync(string projectId, CancellationToken cancellationToken)
    {
        await EnsureUsageLoadedAsync(cancellationToken);
        if (!AtCapacity(projectId))
        {
            return null;
        }

        await SweepAsync(cancellationToken);
        return AtCapacity(projectId)
            ? new FunctionProblem(StatusCodes.Status429TooManyRequests, "functions_idempotency_limit", "Too many stored idempotency answers; retry after older keys expire or call without Idempotency-Key.", TimeSpan.FromSeconds(60))
            : null;
    }

    private bool AtCapacity(string projectId)
    {
        lock (countGate)
        {
            var project = projectUsage.GetValueOrDefault(projectId);
            return totalCount >= MaxPerServer
                || totalBytes >= MaxBytesPerServer
                || project.Count >= MaxPerProject
                || project.Bytes >= MaxBytesPerProject;
        }
    }

    private void TrackStored(IdempotencyRecordInfo record)
    {
        var bytes = BodySize(record);
        lock (countGate)
        {
            var current = projectUsage.GetValueOrDefault(record.ProjectId);
            projectUsage[record.ProjectId] = (current.Count + 1, current.Bytes + bytes);
            totalCount++;
            totalBytes += bytes;
        }
    }

    private async ValueTask EnsureUsageLoadedAsync(CancellationToken cancellationToken)
    {
        lock (countGate)
        {
            if (usageLoaded)
            {
                return;
            }
        }

        await RebuildUsageAsync(cancellationToken);
    }

    private async ValueTask RebuildUsageAsync(CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, (int Count, long Bytes)>(StringComparer.Ordinal);
        var allCount = 0;
        var allBytes = 0L;
        string? cursor = null;
        do
        {
            if (await store.ListPageAsync<IdempotencyRecordInfo>(FunctionStore.Idempotency, 500, cursor, cancellationToken) is not StorePage<IdempotencyRecordInfo> page)
            {
                return;
            }

            foreach (var record in page.Items)
            {
                var bytes = BodySize(record);
                var current = counts.GetValueOrDefault(record.ProjectId);
                counts[record.ProjectId] = (current.Count + 1, current.Bytes + bytes);
                allCount++;
                allBytes += bytes;
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        lock (countGate)
        {
            projectUsage.Clear();
            foreach (var (key, value) in counts)
            {
                projectUsage[key] = value;
            }

            totalCount = allCount;
            totalBytes = allBytes;
            usageLoaded = true;
        }
    }

    public async ValueTask PurgeProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        if (await store.ListAllAsync<IdempotencyRecordInfo>(FunctionStore.Idempotency, new StoreKeys(projectId), MaxPerServer, cancellationToken) is not StorePage<IdempotencyRecordInfo> page)
        {
            return;
        }

        foreach (var record in page.Items)
        {
            _ = await store.DeleteAsync(FunctionStore.Idempotency, FunctionStore.Id(record.ProjectId, record.Key), cancellationToken);
        }

        lock (countGate)
        {
            if (projectUsage.Remove(projectId, out var removed))
            {
                totalCount = Math.Max(0, totalCount - removed.Count);
                totalBytes = Math.Max(0, totalBytes - removed.Bytes);
            }
        }
    }

    public async ValueTask AbandonAsync(IdempotencyClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        for (var i = claim.Asked.Count - 1; i >= 0; i--)
        {
            _ = await AskAsync(claim.Asked[i], "abandon", claim.Started, CancellationToken.None);
        }
    }

    public async ValueTask SaveAsync(IdempotencyClaim claim, IdempotentAnswer answer, string? invocationId)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(answer);
        var now = time.GetUtcNow();
        var expires = now.AddDays(claim.RetentionDays);
        var summary = JsonSerializer.Serialize(new { status = answer.Status, invocationId, completedAt = now }, ServerJson.Options);
        var keepBody = answer.Body.Length <= MaxStoredBody && !BodyOverLimit(claim.Started.ProjectId, answer.Body.Length);
        var record = new IdempotencyRecordInfo(
            claim.Started.ProjectId, claim.Started.Key, claim.Started.Fingerprint, answer.Status,
            keepBody ? Convert.ToBase64String(answer.Body.Span) : null,
            summary, new Dictionary<string, string>(answer.Headers) { ["content-type"] = answer.ContentType }, now, now + FullAnswerFor, expires);
        await Task.WhenAll(claim.Asked.Append(server.Node).Distinct(StringComparer.Ordinal).Select(node => AskAsync(node, "save", record, CancellationToken.None).AsTask()));
    }

    private bool BodyOverLimit(string projectId, long bodyBytes)
    {
        var encoded = (bodyBytes + 2) / 3 * 4;
        lock (countGate)
        {
            var project = projectUsage.GetValueOrDefault(projectId);
            return project.Bytes + encoded > MaxBytesPerProject || totalBytes + encoded > MaxBytesPerServer;
        }
    }

    public async ValueTask SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        string? cursor = null;
        do
        {
            if (await store.ListPageAsync<IdempotencyRecordInfo>(FunctionStore.Idempotency, 500, cursor, cancellationToken) is not StorePage<IdempotencyRecordInfo> page)
            {
                return;
            }

            foreach (var record in page.Items)
            {
                var id = FunctionStore.Id(record.ProjectId, record.Key);
                if (record.ExpiresAt <= now)
                {
                    _ = await store.DeleteAsync(FunctionStore.Idempotency, id, cancellationToken);
                }
                else if (record.Body is not null && now >= record.BodyUntil)
                {
                    _ = await store.PutAsync(FunctionStore.Idempotency, id, new StoreKeys(record.ProjectId, null, ExpiryTag(record.ExpiresAt)), record with { Body = null }, cancellationToken);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        await RebuildUsageAsync(cancellationToken);
    }

    private static string ExpiryTag(DateTimeOffset at) => "exp" + at.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static IdempotentAnswer Answer(IdempotencyRecordInfo found, DateTimeOffset now)
    {
        var headers = new Dictionary<string, string>(found.Headers, StringComparer.OrdinalIgnoreCase);
        headers.Remove("content-type", out var contentType);
        if (now < found.BodyUntil && found.Body is { } body)
        {
            return new IdempotentAnswer(found.Status, contentType ?? "application/json", Convert.FromBase64String(body), headers);
        }

        return new IdempotentAnswer(found.Status, "application/json", Encoding.UTF8.GetBytes(found.Summary), headers);
    }
}
