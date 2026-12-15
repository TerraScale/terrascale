using System.Globalization;
using System.Text;

namespace TerraScale.Server.Features.Containers;

public sealed record ContainerUsageUnavailable(string Message);

public readonly union ContainerUsageOutcome(ContainerUsageResponse, ContainerUsageUnavailable);

public sealed record UsageFileListing(IReadOnlyList<FileInfo> Files);

public readonly union UsageListingOutcome(UsageFileListing, ContainerUsageUnavailable);

public readonly union UsageIndexOutcome(ContainerUsageIndex, ContainerUsageUnavailable);

public sealed partial class ContainerUsageStore(ContainerUsageConfig config, ILogger<ContainerUsageStore> logger) : IDisposable
{
    public const int MaxFiles = 2_000;
    public const long MaxFileBytes = 64L * 1024 * 1024;

    private readonly SemaphoreSlim gate = new(1, 1);
    private (string Fingerprint, ContainerUsageIndex Index)? cached;

    public ContainerUsageRates? Rates => config.Rates;

    public async ValueTask<ContainerUsageOutcome> QueryAsync(string projectId, long from, long to, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projectId);
        return await LoadAsync(cancellationToken) switch
        {
            ContainerUsageIndex ready => Answer(ready, projectId, from, to),
            ContainerUsageUnavailable unavailable => unavailable,
        };
    }

    public void Dispose() => gate.Dispose();

    private ContainerUsageOutcome Answer(ContainerUsageIndex index, string projectId, long from, long to)
    {
        try
        {
            return index.Query(projectId, from, to, config.Rates);
        }
        catch (OverflowException)
        {
            return new ContainerUsageUnavailable("Container usage totals exceed the supported range; narrow the window.");
        }
    }

    private async ValueTask<UsageIndexOutcome> LoadAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return List() switch
            {
                UsageFileListing listing => await RefreshAsync(listing.Files, cancellationToken),
                ContainerUsageUnavailable unavailable => unavailable,
            };
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<UsageIndexOutcome> RefreshAsync(IReadOnlyList<FileInfo> files, CancellationToken cancellationToken)
    {
        var fingerprint = Fingerprint(files);
        if (cached is { } current && string.Equals(current.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return current.Index;
        }

        var index = await BuildAsync(files, cancellationToken);
        if (index is ContainerUsageIndex built)
        {
            cached = (fingerprint, built);
        }

        return index;
    }

    private UsageListingOutcome List()
    {
        try
        {
            var directory = new DirectoryInfo(config.Directory);
            if (!directory.Exists || directory.LinkTarget is not null)
            {
                LogSourceMissing(logger, config.Directory);
                return new ContainerUsageUnavailable("The container usage source is not available on this node.");
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = false,
                MatchType = MatchType.Simple,
                MatchCasing = MatchCasing.CaseSensitive,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint | FileAttributes.Directory,
            };
            var files = directory.EnumerateFiles("*.json", options)
                .Where(static file => !file.Name.StartsWith('.') && file.LinkTarget is null)
                .Take(MaxFiles + 1)
                .ToList();
            if (files.Count > MaxFiles)
            {
                LogTooManyFiles(logger, config.Directory, MaxFiles);
                return new ContainerUsageUnavailable("The container usage source holds too many exports.");
            }

            files.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
            return new UsageFileListing(files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogSourceMissing(logger, config.Directory);
            return new ContainerUsageUnavailable("The container usage source is not available on this node.");
        }
    }

    private async ValueTask<UsageIndexOutcome> BuildAsync(IReadOnlyList<FileInfo> files, CancellationToken cancellationToken)
    {
        var accepted = new List<AcceptedUsageReport>(files.Count);
        var rejected = 0;
        foreach (var file in files)
        {
            var outcome = await ReadAsync(file, cancellationToken);
            switch (outcome)
            {
                case AcceptedUsageReport report:
                    accepted.Add(report);
                    break;
                case RejectedUsageReport rejection:
                    rejected++;
                    LogRejected(logger, file.Name, rejection.Reason);
                    break;
            }
        }

        try
        {
            return ContainerUsageIndex.Build(accepted, rejected);
        }
        catch (OverflowException)
        {
            return new ContainerUsageUnavailable("Container usage totals exceed the supported range.");
        }
    }

    private static async ValueTask<UsageReportOutcome> ReadAsync(FileInfo file, CancellationToken cancellationToken)
    {
        if (file.Length > MaxFileBytes)
        {
            return new RejectedUsageReport($"larger than {MaxFileBytes.ToString(CultureInfo.InvariantCulture)} bytes");
        }

        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            };
            await using var stream = new FileStream(file.FullName, options);
            if (stream.Length > MaxFileBytes)
            {
                return new RejectedUsageReport($"larger than {MaxFileBytes.ToString(CultureInfo.InvariantCulture)} bytes");
            }

            return await ContainerUsageSource.ReadAsync(stream, file.Name, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RejectedUsageReport($"unreadable: {ex.GetType().Name}");
        }
    }

    private static string Fingerprint(IReadOnlyList<FileInfo> files)
    {
        var builder = new StringBuilder();
        foreach (var file in files)
        {
            builder.Append(file.Name).Append('\0')
                .Append(file.Length.ToString(CultureInfo.InvariantCulture)).Append('\0')
                .Append(file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return builder.ToString();
    }

    [LoggerMessage(EventId = 8701, Level = LogLevel.Warning, Message = "Container usage source directory {Directory} is missing, a link or unreadable")]
    private static partial void LogSourceMissing(ILogger logger, string directory);

    [LoggerMessage(EventId = 8702, Level = LogLevel.Warning, Message = "Container usage source directory {Directory} holds more than {MaxFiles} exports")]
    private static partial void LogTooManyFiles(ILogger logger, string directory, int maxFiles);

    [LoggerMessage(EventId = 8703, Level = LogLevel.Warning, Message = "Ignored container usage export {File}: {Reason}")]
    private static partial void LogRejected(ILogger logger, string file, string reason);
}
