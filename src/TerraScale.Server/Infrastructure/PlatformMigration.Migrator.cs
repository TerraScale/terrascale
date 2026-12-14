using System.Text.Json;
using TerraScale.Engine;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator : IAsyncDisposable
{
    private const string JournalFile = "journal.json";
    private const string LockFile = "migration.lock";
    private const string SnapshotsDirectory = "snapshots";
    private const string ReportsDirectory = "reports";
    private const string RehearsalDirectory = "rehearsal";
    private const string StagingDirectory = "staging";
    private const string RollbackDirectory = "rollback";

    private readonly PlatformMigrationOptions _options;
    private readonly TimeProvider _time;
    private DocumentEngine? _live;
    private DocumentEngine? _rehearsal;
    private DocumentEngine? _staging;
    private DocumentEngine? _rollbackEngine;
    private FileStream? _lock;
    private FileStream? _layoutLease;
    private bool _exclusive;

    public PlatformMigrator(PlatformMigrationOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _options = options with
        {
            DataDirectory = Path.GetFullPath(options.DataDirectory),
            RunDirectory = Path.GetFullPath(options.RunDirectory),
            BatchSize = Math.Clamp(options.BatchSize, 1, 500),
        };
        _time = timeProvider;
    }

    public string RunDirectory => _options.RunDirectory;

    private string JournalPath => Path.Combine(_options.RunDirectory, JournalFile);

    private DocumentEngine Live => _live ??= new DocumentEngine(_options.DataDirectory, _time, _options.Node);

    private DocumentEngine Rehearsal => _rehearsal ??= new DocumentEngine(Path.Combine(_options.RunDirectory, RehearsalDirectory), _time, _options.Node);

    private DocumentEngine Staging => _staging ??= new DocumentEngine(Path.Combine(_options.RunDirectory, StagingDirectory), _time, _options.Node);

    private DocumentEngine RollbackStage => _rollbackEngine ??= new DocumentEngine(Path.Combine(_options.RunDirectory, RollbackDirectory), _time, _options.Node);

    public async ValueTask DisposeAsync()
    {
        foreach (var engine in (DocumentEngine?[])[_live, _rehearsal, _staging, _rollbackEngine])
        {
            if (engine is not null)
            {
                await engine.DisposeAsync();
            }
        }

        if (_layoutLease is not null)
        {
            await _layoutLease.DisposeAsync();
        }

        if (_lock is not null)
        {
            await _lock.DisposeAsync();
        }
    }

    public MigrationOutcome Status()
    {
        var loaded = LoadJournal();
        return loaded switch
        {
            MigrationJournal journal => Report("status", journal, [
                new MigrationCheck("phase", true, journal.Phase.ToString()),
                new MigrationCheck("fence", true, DescribeFence(journal)),
                new MigrationCheck("capture_seq", true, journal.CaptureSeq.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ]),
            StepFailure failure => new MigrationFailed("status", failure.Detail),
        };
    }

    private string DescribeFence(MigrationJournal journal) =>
        PlatformMigrationFence.Read(_options.DataDirectory) switch
        {
            PlatformMigrationFenceRecord fence when string.Equals(fence.RunId, journal.RunId, StringComparison.Ordinal) => $"held by this run since {fence.FencedAt:O}",
            PlatformMigrationFenceRecord fence => $"held by run '{fence.RunId}'",
            PlatformFenceAbsent => "absent",
            PlatformFenceUnreadable unreadable => unreadable.Detail,
        };

    private string? AcquireRunLock()
    {
        if (_lock is not null)
        {
            return null;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(_options.RunDirectory);
            }
            else
            {
                Directory.CreateDirectory(_options.RunDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            _lock = new FileStream(Path.Combine(_options.RunDirectory, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return null;
        }
        catch (IOException ex)
        {
            return $"Another migration process holds this run directory: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            return ex.Message;
        }
    }

    private string? ValidateDirectories()
    {
        var data = EnsureTrailingSeparator(_options.DataDirectory);
        var run = EnsureTrailingSeparator(_options.RunDirectory);
        if (run.StartsWith(data, StringComparison.Ordinal) || data.StartsWith(run, StringComparison.Ordinal))
        {
            return "The run directory and the data directory must not contain each other.";
        }

        if (!Directory.Exists(Path.Combine(_options.DataDirectory, "dbs")))
        {
            return $"'{_options.DataDirectory}' is not a TerraScale data directory.";
        }

        return string.IsNullOrWhiteSpace(_options.Node) ? "A node id is required." : null;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private readonly union JournalRead(MigrationJournal, StepFailure);

    private JournalRead LoadJournal()
    {
        if (!File.Exists(JournalPath))
        {
            return new StepFailure($"No migration run at '{_options.RunDirectory}'; run plan first.");
        }

        try
        {
            var journal = JsonSerializer.Deserialize<MigrationJournal>(File.ReadAllBytes(JournalPath), ServerJson.Options);
            return journal switch
            {
                { Format: MigrationJournal.CurrentFormat } current
                    when string.Equals(current.DataDirectory, _options.DataDirectory, StringComparison.Ordinal)
                    && string.Equals(current.Node, _options.Node, StringComparison.Ordinal) => current,
                { Format: MigrationJournal.CurrentFormat } => new StepFailure("This run belongs to a different data directory or node."),
                { } other => new StepFailure($"Journal format {other.Format} is not supported."),
                null => new StepFailure("The journal is empty."),
            };
        }
        catch (JsonException ex)
        {
            return new StepFailure($"The journal is not valid: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new StepFailure(ex.Message);
        }
    }

    private string? SaveJournal(MigrationJournal journal) =>
        PlatformMigrationFiles.WriteDurable(JournalPath, JsonSerializer.SerializeToUtf8Bytes(journal, ServerJson.Options));

    private void SaveReport(MigrationReport report)
    {
        var name = $"{report.Step}-{_time.GetUtcNow():yyyyMMddTHHmmssfffZ}.json";
        _ = PlatformMigrationFiles.WriteDurable(
            Path.Combine(_options.RunDirectory, ReportsDirectory, name),
            JsonSerializer.SerializeToUtf8Bytes(report, ServerJson.Options));
    }

    private readonly union Opened(MigrationJournal, MigrationRefused, MigrationFailed);

    private string? AcquireLayoutLease(bool exclusive)
    {
        if (_layoutLease is not null)
        {
            if (_exclusive || !exclusive)
            {
                return null;
            }

            _layoutLease.Dispose();
            _layoutLease = null;
        }

        return PlatformMigrationLease.Acquire(_options.DataDirectory, exclusive) switch
        {
            FileStream held => HoldLayoutLease(held, exclusive),
            PlatformLeaseUnavailable unavailable => unavailable.Detail,
        };
    }

    private string? HoldLayoutLease(FileStream held, bool exclusive)
    {
        _layoutLease = held;
        _exclusive = exclusive;
        return null;
    }

    private Opened Open(string step, Func<MigrationJournal, string?> precondition)
    {
        if (ValidateDirectories() is { } invalid)
        {
            return new MigrationFailed(step, invalid);
        }

        if (AcquireRunLock() is { } locked)
        {
            return new MigrationFailed(step, locked);
        }

        return LoadJournal() switch
        {
            MigrationJournal journal when precondition(journal) is { } reason =>
                new MigrationRefused(EmptyReport(step, journal), reason),
            MigrationJournal journal when AcquireLayoutLease(step is "verify" or "cutover" or "rollback" or "release") is { } busy =>
                new MigrationRefused(EmptyReport(step, journal), busy),
            MigrationJournal journal => journal,
            StepFailure failure => new MigrationFailed(step, failure.Detail),
        };
    }

    private static async ValueTask<MigrationOutcome> RunAsync(Opened opened, Func<MigrationJournal, ValueTask<MigrationOutcome>> step) =>
        opened switch
        {
            MigrationJournal journal => await step(journal),
            MigrationRefused refused => refused,
            MigrationFailed failed => failed,
        };

    private static MigrationOutcome Run(Opened opened, Func<MigrationJournal, MigrationOutcome> step) =>
        opened switch
        {
            MigrationJournal journal => step(journal),
            MigrationRefused refused => refused,
            MigrationFailed failed => failed,
        };

    private string? FenceHeldByRun(MigrationJournal journal) =>
        PlatformMigrationFence.Read(_options.DataDirectory) switch
        {
            PlatformMigrationFenceRecord fence when string.Equals(fence.RunId, journal.RunId, StringComparison.Ordinal) => null,
            PlatformMigrationFenceRecord fence => $"Run '{fence.RunId}' holds the write fence.",
            PlatformFenceAbsent => "This step needs the write fence; run fence and stop the server first.",
            PlatformFenceUnreadable unreadable => unreadable.Detail,
        };

    private string? FenceNotHeldByOtherRun(MigrationJournal journal) =>
        PlatformMigrationFence.Read(_options.DataDirectory) switch
        {
            PlatformMigrationFenceRecord fence when string.Equals(fence.RunId, journal.RunId, StringComparison.Ordinal) => null,
            PlatformMigrationFenceRecord fence => $"Run '{fence.RunId}' holds the write fence.",
            PlatformFenceAbsent => null,
            PlatformFenceUnreadable unreadable => unreadable.Detail,
        };

    private static MigrationReport EmptyReport(string step, MigrationJournal journal) =>
        new(step, journal.RunId, journal.Phase, [], [], []);

    private MigrationOutcome Report(
        string step,
        MigrationJournal journal,
        IReadOnlyList<MigrationCheck> checks,
        IReadOnlyList<CollectionReport>? collections = null,
        IReadOnlyList<CollectionComparison>? comparisons = null)
    {
        var report = new MigrationReport(step, journal.RunId, journal.Phase, checks, collections ?? [], comparisons ?? []);
        SaveReport(report);
        return report.Passed
            ? report
            : new MigrationRefused(report, string.Join("; ", report.Checks.Where(static check => !check.Passed).Select(static check => $"{check.Name}: {check.Detail}"))
                + string.Concat(report.Comparisons.Where(static comparison => !comparison.Matches).Select(static comparison =>
                    $"; {comparison.Collection} differs (missing {comparison.Missing}, extra {comparison.Extra}, different {comparison.Different})")));
    }

    private MigrationOutcome Commit(string step, MigrationJournal journal, string detail, IReadOnlyList<MigrationCheck> checks,
        IReadOnlyList<CollectionReport>? collections = null, IReadOnlyList<CollectionComparison>? comparisons = null)
    {
        var recorded = journal.Record(_time.GetUtcNow(), step, detail);
        return SaveJournal(recorded) switch
        {
            null => Report(step, recorded, checks, collections, comparisons),
            { } failure => new MigrationFailed(step, $"The journal could not be saved: {failure}"),
        };
    }

    private static MigrationCheck Pass(string name, string detail) => new(name, true, detail);

    private static MigrationCheck Fail(string name, string detail) => new(name, false, detail);
}
