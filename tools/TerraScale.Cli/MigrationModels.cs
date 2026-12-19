using System.Text.Json.Serialization;
using TerraScale.Engine;

namespace TerraScale.Cli;

internal static class MigrationLimits
{
    internal const int DefaultBatchSize = 100;
    internal const int MaxBatchSize = DocumentEngine.MaxTransactionOperations;
    internal const int MaxDocumentBytes = 1_900_000;
    internal const int MaxBatchBytes = 1_500_000;
    internal const int MaxRawBlobBytes = 1_350_000;
    internal const int MaxJsonDepth = 64;
    internal const int MaxCsvColumns = 2048;
    internal const int MaxSampleIds = 3;
    internal const int InitialJsonBufferBytes = 64 * 1024;
    internal const int MaxJsonBufferBytes = 2 * 1024 * 1024 + 65_536;
}

[JsonConverter(typeof(JsonStringEnumConverter<MigrationSource>))]
internal enum MigrationSource
{
    Firebase,
    Supabase,
    Turso,
}

[JsonConverter(typeof(JsonStringEnumConverter<MigrationWriteMode>))]
internal enum MigrationWriteMode
{
    Upsert,
    Insert,
}

internal sealed record MigrationRemoteConfig(Uri Endpoint, string? ProjectId, string Token);

internal sealed record MigrationOptions(
    MigrationSource Source,
    string InputPath,
    string? Database,
    string? Collection,
    IReadOnlySet<string>? Only,
    string? IdField,
    int BatchSize,
    MigrationWriteMode Mode,
    bool DryRun,
    bool JsonOutput,
    char CsvDelimiter,
    bool ParseCsvValues,
    MigrationRemoteConfig? Remote);

internal sealed record MigrationHelpRequest;

internal sealed record MigrationError(string Message, int ExitCode = 1, string Code = "migration_error", string? RequestId = null);

internal sealed record MigrationSuccess;

internal readonly union MigrateArgsOutcome(MigrationOptions, MigrationHelpRequest, MigrationError);

internal readonly union MigrationStepOutcome(MigrationSuccess, MigrationError);

internal readonly union MigrationRunOutcome(MigrationReport, MigrationError);

internal sealed record MigrationCollectionSummary(
    string Collection,
    string SourceName,
    bool Created,
    long Documents,
    long Batches,
    long Bytes,
    long NormalizedIds,
    long SkippedNulls,
    long WrappedScalars,
    long EncodedBlobs,
    long DroppedIdFields,
    IReadOnlyList<string> SampleIds);

internal sealed record MigrationReport(
    MigrationSource Source,
    string InputPath,
    string? Database,
    bool DatabaseCreated,
    bool DryRun,
    MigrationWriteMode Mode,
    int BatchSize,
    long TotalDocuments,
    long TotalBatches,
    long TotalBytes,
    long ElapsedMilliseconds,
    IReadOnlyList<MigrationCollectionSummary> Collections);
