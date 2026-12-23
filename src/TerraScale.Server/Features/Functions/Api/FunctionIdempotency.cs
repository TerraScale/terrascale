using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public sealed record IdempotentAnswer(int Status, string ContentType, ReadOnlyMemory<byte> Body, IReadOnlyDictionary<string, string> Headers);

public sealed class IdempotencyClaim(string id, string projectId, string keyHash, string fingerprint, int retentionDays, Action release) : IDisposable
{
    private int released;

    public string Id { get; } = id;

    public string ProjectId { get; } = projectId;

    public string KeyHash { get; } = keyHash;

    public string Fingerprint { get; } = fingerprint;

    public int RetentionDays { get; } = retentionDays;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
        {
            release();
        }
    }
}

public sealed record IdempotencyNone;

public sealed record IdempotencyReplay(IdempotentAnswer Answer);

public readonly union IdempotencyStart(IdempotencyNone, IdempotencyClaim, IdempotencyReplay, FunctionProblem);

public sealed class FunctionIdempotency(FunctionStore store, TimeProvider time)
{
    public const string KeyHeader = "Idempotency-Key";
    public const string RetentionHeader = "Idempotency-Retention";
    public const string ReplayedHeader = "Idempotent-Replayed";
    public const int MaxKeyLength = 255;
    public const int MaxRetentionDays = 30;
    public const int MaxStoredBody = 1024 * 1024;
    public static readonly TimeSpan FullAnswerFor = TimeSpan.FromHours(24);

    private readonly ConcurrentDictionary<string, TaskCompletionSource> inFlight = new(StringComparer.Ordinal);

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
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (!inFlight.TryAdd(id, mine))
        {
            if (inFlight.TryGetValue(id, out var other))
            {
                await other.Task.WaitAsync(cancellationToken);
            }
        }

        var claim = new IdempotencyClaim(id, projectId, keyHash, fingerprint, retention, () =>
        {
            inFlight.TryRemove(new KeyValuePair<string, TaskCompletionSource>(id, mine));
            mine.TrySetResult();
        });
        var now = time.GetUtcNow();
        switch (await store.GetAsync<IdempotencyRecordInfo>(FunctionStore.Idempotency, id, cancellationToken))
        {
            case IdempotencyRecordInfo found when found.ExpiresAt > now && found.Fingerprint != fingerprint:
                claim.Dispose();
                return new FunctionProblem(StatusCodes.Status422UnprocessableEntity, "idempotency_key_reused", $"This {KeyHeader} was used for a different request in the last {Math.Max(1, (int)(found.ExpiresAt - found.CreatedAt).TotalDays)} days; use a new key for a new request.");
            case IdempotencyRecordInfo found when found.ExpiresAt > now:
                claim.Dispose();
                return new IdempotencyReplay(Answer(found, now));
            case IdempotencyRecordInfo:
            case StoreMissing:
                return claim;
            case StoreFailed:
                claim.Dispose();
                return new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "functions_unavailable", $"The {KeyHeader} record could not be read right now; nothing was run.", TimeSpan.FromSeconds(2));
        }

        claim.Dispose();
        return new IdempotencyNone();
    }

    public async ValueTask SaveAsync(IdempotencyClaim claim, IdempotentAnswer answer, string? invocationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(answer);
        var now = time.GetUtcNow();
        var expires = now.AddDays(claim.RetentionDays);
        var summary = JsonSerializer.Serialize(new { status = answer.Status, invocationId, completedAt = now }, ServerJson.Options);
        var record = new IdempotencyRecordInfo(
            claim.ProjectId, claim.KeyHash, claim.Fingerprint, answer.Status,
            answer.Body.Length <= MaxStoredBody ? Convert.ToBase64String(answer.Body.Span) : null,
            summary, new Dictionary<string, string>(answer.Headers) { ["content-type"] = answer.ContentType }, now, now + FullAnswerFor, expires);
        await store.PutAsync(FunctionStore.Idempotency, claim.Id, new StoreKeys(claim.ProjectId, null, ExpiryTag(expires)), record, cancellationToken);
    }

    public async ValueTask SweepAsync(CancellationToken cancellationToken)
    {
        var today = time.GetUtcNow();
        for (var back = 1; back <= MaxRetentionDays + 1; back++)
        {
            if (await store.ListTaggedAsync<IdempotencyRecordInfo>(FunctionStore.Idempotency, ExpiryTag(today.AddDays(-back)), 1000, cancellationToken) is not StorePage<IdempotencyRecordInfo> page)
            {
                return;
            }

            foreach (var record in page.Items)
            {
                await store.DeleteAsync(FunctionStore.Idempotency, FunctionStore.Id(record.ProjectId, record.Key), cancellationToken);
            }
        }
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
