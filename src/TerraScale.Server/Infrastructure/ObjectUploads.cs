using TerraScale.Engine;
using TerraScale.Storage;

namespace TerraScale.Server.Infrastructure;

public static partial class ObjectUploads
{
    public const string RefusedMessage =
        "This node reached its daily limit for background uploads to object storage. The database stays available; retry later.";

    public static IServiceCollection AddMeteredObjectStore(this IServiceCollection services)
    {
        services.AddSingleton(static sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ObjectUploads));
            return new ObjectUploadBudget(
                sp.GetRequiredService<ServerConfig>().DataDirectory,
                () => Measure(sp.GetRequiredService<DocumentEngine>()),
                notice => Log(logger, notice),
                sp.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton(static sp => new ObjectStoreClient(
            sp.GetRequiredService<StorageConfig>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ObjectUploadBudget>()));
        return services;
    }

    public static TimeSpan RetryAfter(DateTimeOffset retryAt, TimeProvider timeProvider)
    {
        var wait = retryAt - timeProvider.GetUtcNow();
        return wait > TimeSpan.FromMinutes(1) ? wait : TimeSpan.FromMinutes(1);
    }

    private static LocalDataSize Measure(DocumentEngine engine)
    {
        var bytes = 0L;
        var databases = 0L;
        foreach (var (databaseKey, _) in engine.EnumerateDatabaseFiles())
        {
            var path = engine.ResolveDatabasePath(databaseKey);
            bytes += Length(path) + Length($"{path}-wal");
            databases++;
        }

        return new LocalDataSize(bytes, databases);
    }

    private static long Length(string path) => new FileInfo(path) is { Exists: true } file ? file.Length : 0;

    private static void Log(ILogger logger, ObjectUploadNotice notice)
    {
        switch (notice)
        {
            case ObjectUploadsExhausted { Usage: var usage }:
                LogExhausted(logger, usage.WindowBytes, usage.BudgetBytes, usage.WindowPuts, usage.BudgetPuts, usage.RetryAt);
                break;
            case ObjectUploadsResumed { Usage: var usage }:
                LogResumed(logger, usage.WindowBytes, usage.BudgetBytes, usage.WindowPuts, usage.BudgetPuts, usage.RefusedTotal);
                break;
            case ObjectUploadLedgerLost lost:
                LogLedgerLost(logger, lost.Path);
                break;
            case ObjectUploadLedgerUnavailable unavailable:
                LogLedgerUnavailable(logger, unavailable.Path, unavailable.Detail);
                break;
        }
    }

    [LoggerMessage(EventId = 7460, Level = LogLevel.Error, Message = "Background uploads to object storage are held: {WindowBytes} of {BudgetBytes} bytes and {WindowPuts} of {BudgetPuts} requests used in 24 hours; next room at {RetryAt:O}")]
    private static partial void LogExhausted(ILogger logger, long windowBytes, long budgetBytes, long windowPuts, long budgetPuts, DateTimeOffset retryAt);

    [LoggerMessage(EventId = 7461, Level = LogLevel.Information, Message = "Background uploads to object storage resumed: {WindowBytes} of {BudgetBytes} bytes and {WindowPuts} of {BudgetPuts} requests used in 24 hours, {RefusedTotal} refused in total")]
    private static partial void LogResumed(ILogger logger, long windowBytes, long budgetBytes, long windowPuts, long budgetPuts, long refusedTotal);

    [LoggerMessage(EventId = 7462, Level = LogLevel.Error, Message = "The upload ledger {Path} is damaged, so the last 24 hours count as fully used and background uploads are held")]
    private static partial void LogLedgerLost(ILogger logger, string path);

    [LoggerMessage(EventId = 7463, Level = LogLevel.Error, Message = "The upload ledger {Path} cannot be used, so background uploads are held: {Detail}")]
    private static partial void LogLedgerUnavailable(ILogger logger, string path, string detail);
}
