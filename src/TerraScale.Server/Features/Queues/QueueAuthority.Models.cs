using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public static class QueueOwnerStates
{
    public const string Serving = "serving";
    public const string Moving = "moving";
    public const string Released = "released";
}

public static class QueueLeaseStates
{
    public const string Active = "active";
    public const string Stopped = "stopped";
}

public sealed record QueueOwnerPayload(
    string State,
    string Owner,
    string Region,
    long Term,
    string BucketId = "",
    string? ProjectId = null,
    string? DatabaseId = null,
    string? DatabaseName = null,
    string? ToNode = null,
    string? ToRegion = null,
    string? MoveId = null,
    long LastSeq = 0,
    long RestoreEpoch = 0,
    int LeaseVersion = 0,
    string? LeaseId = null);

public sealed record NodeLeasePayload(
    string Node,
    string Region,
    string LeaseId,
    long Seq,
    string State,
    int LeaseVersion = QueueOwnerEncoding.CurrentLeaseVersion);

public sealed record QueueBucketMeta(string BucketId);

public sealed record QueuePingResponse(bool Ok, int LeaseVersion = 0);

public sealed record QueueKnownResponse(QueueOwnerPayload? Entry);

public sealed record QueueHasSeqResponse(bool HasSeq);

public sealed record QueueLeaseGrantRequest(
    string Node,
    string LeaseId,
    long Seq,
    int LeaseVersion);

public sealed record QueueLeaseGrantResponse(
    bool Granted,
    int LeaseVersion,
    string? Reason = null);

public sealed record QueueTakeoverApproveRequest(
    string TargetNode,
    string? LeaseId,
    string RequesterNode,
    int LeaseVersion);

public sealed record QueueTakeoverApproveResponse(
    bool Approved,
    int LeaseVersion,
    string? CurrentLeaseId = null,
    string? Reason = null);

public sealed record QueueProgressRequest(
    string OwnerNode,
    IReadOnlyList<string> DatabaseKeys);

public sealed record QueueProgressEntry(
    string DatabaseKey,
    long RestoreEpoch,
    long OwnerCursor,
    long LastSeq,
    long MaxHlc);

public sealed record QueueProgressResponse(
    bool Ready,
    int LeaseVersion,
    IReadOnlyList<QueueProgressEntry> Entries);

public sealed record QueueRefreshBatchRequest(IReadOnlyList<string> Keys);

public sealed record QueueOwnerMoveRequest(
    string? ProjectId = null,
    string? Database = null,
    string? FromNode = null,
    string? ToNode = null,
    bool DryRun = false,
    int Limit = 16,
    string? Cursor = null);

public sealed record QueueOwnerMoveItem(
    string ProjectId,
    string DatabaseId,
    string DatabaseName,
    string FromNode,
    string ToNode,
    long Term,
    string Status,
    string? Detail = null);

public sealed record QueueOwnerMoveResponse(
    bool DryRun,
    IReadOnlyList<QueueOwnerMoveItem> Moves,
    string? NextCursor = null);

internal sealed record LocalQueueOwner(string ProjectId, string DatabaseId, string DbKey = "", long Term = 0, long LeaseGeneration = 0);

internal readonly record struct DbScopeGuard(QueueAuthority? Authority, string? Previous) : IDisposable
{
    public void Dispose()
    {
        if (Authority is not null)
        {
            Authority.RestoreScope(Previous);
        }
    }
}

internal readonly record struct QueueOpHandle(QueueAuthority? Authority, string DbKey, long Generation, long Term, bool Allowed) : IDisposable
{
    public bool StillValid() =>
        Allowed && (Authority is null || Authority.IsOperationStillValid(DbKey, Generation, Term));

    public void Dispose()
    {
        if (Allowed) { Authority?.ExitOperation(DbKey); }
    }
}

internal static class QueueOwnerEncoding
{
    public const string BucketMetaKey = "meta.bucket";
    public const string LeasePrefix = "lease.";
    public const int CurrentLeaseVersion = 1;
    public const int MaxMoveBatch = 16;

    public static int StateRank(string state) =>
        state switch
        {
            QueueOwnerStates.Serving => 0,
            QueueOwnerStates.Moving => 1,
            QueueOwnerStates.Released => 2,
            _ => -1,
        };

    public static bool IsServing(QueueOwnerPayload payload) =>
        string.Equals(payload.State, QueueOwnerStates.Serving, StringComparison.Ordinal);

    public static bool IsLeaseKey(string key) =>
        key.StartsWith(LeasePrefix, StringComparison.Ordinal);

    public static string NodeLeaseKey(string node) =>
        LeasePrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(node)));

    public static string DatabaseKeyHash(string projectId, string databaseId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{projectId}:{databaseId}")));

    public static byte[] Serialize<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, ServerJson.Options);

    public static QueueBucketMeta? ParseBucketMeta(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty) { return null; }
        try
        {
            var meta = JsonSerializer.Deserialize<QueueBucketMeta>(utf8, ServerJson.Options);
            return meta is { BucketId.Length: > 0 } ? meta : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static NodeLeasePayload? ParseLease(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty) { return null; }
        try
        {
            var parsed = JsonSerializer.Deserialize<NodeLeasePayload>(utf8, ServerJson.Options);
            return parsed is { Node.Length: > 0, LeaseId.Length: > 0, Seq: > 0, State: QueueLeaseStates.Active or QueueLeaseStates.Stopped }
                ? parsed
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static QueueOwnerPayload? ParseOwner(ReadOnlySpan<byte> utf8, Func<string, string?> resolveRegion)
    {
        if (utf8.IsEmpty) { return null; }
        var i = 0;
        while (i < utf8.Length && utf8[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') { i++; }
        var trimmed = utf8[i..];
        if (trimmed.IsEmpty) { return null; }
        if (trimmed[0] == (byte)'{')
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<QueueOwnerPayload>(utf8, ServerJson.Options);
                if (parsed is not { Owner.Length: > 0 }) { return null; }
                var state = string.IsNullOrEmpty(parsed.State) ? QueueOwnerStates.Serving : parsed.State;
                if (StateRank(state) < 0) { return null; }
                var region = string.IsNullOrEmpty(parsed.Region) ? resolveRegion(parsed.Owner) ?? string.Empty : parsed.Region;
                return parsed with { State = state, Region = region };
            }
            catch (JsonException)
            {
                return null;
            }
        }

        string legacy;
        if (trimmed[0] == (byte)'"')
        {
            try { legacy = JsonSerializer.Deserialize<string>(utf8, ServerJson.Options) ?? string.Empty; }
            catch (JsonException) { return null; }
        }
        else
        {
            legacy = Encoding.UTF8.GetString(trimmed).Trim();
        }
        return legacy.Length > 0 ? new QueueOwnerPayload(QueueOwnerStates.Serving, legacy, resolveRegion(legacy) ?? string.Empty, 0) : null;
    }
}
