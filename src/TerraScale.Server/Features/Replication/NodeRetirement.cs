using System.Globalization;
using System.Text.Json.Serialization;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public readonly record struct LocalWritesSealed(long SealedAtMs);

public readonly record struct LocalWritesOpen;

public readonly record struct RetirementMarkerFailed(string Detail);

public readonly union RetirementOutcome(LocalWritesSealed, LocalWritesOpen, RetirementMarkerFailed);

public sealed record RetirementState(
    bool Sealed,
    long? SealedAt);

public sealed record HandoffDatabase(
    string Db,
    long LocalSeq,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BestPeer,
    long BestPeerSeq);

public sealed record HandoffUnacknowledged(int Count, IReadOnlyList<HandoffDatabase> Items);

public sealed record HandoffFiles(long HeadSeq, long BestPeerSeq);

public sealed record HandoffReport(
    bool Sealed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? SealedAt,
    int Databases,
    HandoffUnacknowledged Unacknowledged,
    IReadOnlyList<string> SoleHolders,
    IReadOnlyList<string> ColdSoleHolders,
    HandoffFiles Files,
    bool Complete);

public sealed class NodeRetirement
{
    public const string MarkerFileName = "local-writes.sealed";

    private readonly string _markerPath;
    private readonly DocumentEngine _engine;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _lock = new();
    private long _sealedAtMs;

    public NodeRetirement(string dataDirectory, DocumentEngine engine, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _markerPath = MarkerPath(dataDirectory);
        _engine = engine;
        _timeProvider = timeProvider;
        if (ReadMarker(_markerPath) is { } sealedAtMs)
        {
            _sealedAtMs = sealedAtMs;
            engine.SealLocalWrites();
        }
    }

    public bool Sealed => Volatile.Read(ref _sealedAtMs) > 0;

    public long? SealedAtMs => Volatile.Read(ref _sealedAtMs) is > 0 and var sealedAtMs ? sealedAtMs : null;

    public static DocumentEngine Restore(DocumentEngine engine, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.ScopeLocalWriteSeal(ReplicationCoordinator.IsReplicableDatabaseKey);
        if (ReadMarker(MarkerPath(dataDirectory)) is not null)
        {
            engine.SealLocalWrites();
        }

        return engine;
    }

    public RetirementOutcome Seal()
    {
        lock (_lock)
        {
            if (_sealedAtMs > 0)
            {
                _engine.SealLocalWrites();
                return new LocalWritesSealed(_sealedAtMs);
            }

            var sealedAtMs = Math.Max(1, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
            var staged = $"{_markerPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(staged, sealedAtMs.ToString(CultureInfo.InvariantCulture));
                File.Move(staged, _markerPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DeleteQuietly(staged);
                return new RetirementMarkerFailed($"The seal marker '{_markerPath}' could not be written: {ex.Message}");
            }

            _engine.SealLocalWrites();
            Volatile.Write(ref _sealedAtMs, sealedAtMs);
            return new LocalWritesSealed(sealedAtMs);
        }
    }

    public RetirementOutcome Unseal()
    {
        lock (_lock)
        {
            try
            {
                File.Delete(_markerPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new RetirementMarkerFailed($"The seal marker '{_markerPath}' could not be removed: {ex.Message}");
            }

            _engine.UnsealLocalWrites();
            Volatile.Write(ref _sealedAtMs, 0);
            return new LocalWritesOpen();
        }
    }

    private static string MarkerPath(string dataDirectory) => Path.Combine(dataDirectory, MarkerFileName);

    private static long? ReadMarker(string markerPath)
    {
        try
        {
            if (!File.Exists(markerPath))
            {
                return null;
            }

            return long.TryParse(File.ReadAllText(markerPath).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sealedAtMs) && sealedAtMs > 0
                ? sealedAtMs
                : Math.Max(1, new DateTimeOffset(File.GetLastWriteTimeUtc(markerPath), TimeSpan.Zero).ToUnixTimeMilliseconds());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 1;
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
