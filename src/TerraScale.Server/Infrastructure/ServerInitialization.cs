using TerraScale.Engine;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Realtime;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Infrastructure;

public readonly record struct StartupReady;

public readonly record struct StartupFailed(string Component, string Reason);

public readonly union StartupOutcome(StartupReady, StartupFailed);

public interface IServerInitializer
{
    int Order => 10;

    ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken);
}

public sealed class TerraScaleStartupService(
    ProductionConfigValid productionConfig,
    MailConfig mailConfig,
    IReadOnlyList<IMailTransport> mailProviders,
    IEnumerable<IServerInitializer> initializers,
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    ILoggerFactory loggerFactory) : IHostedLifecycleService
{
    private static readonly TimeSpan SlowStep = TimeSpan.FromSeconds(1);

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var engine = services.GetRequiredService<DocumentEngine>();
        engine.ListenerFaulted = new ListenerFaultLog(services.GetRequiredService<TimeProvider>(), loggerFactory.CreateLogger<ListenerFaultLog>()).Report;
        EngineTieringWiring.GuardUntilWired(engine);
        var startupLogger = loggerFactory.CreateLogger("TerraScale.Startup");
        StartupLog.SecurityPosture(startupLogger, services.GetRequiredService<ServerConfig>().IsProduction ? "production" : "local development");
        foreach (var warning in productionConfig.Warnings)
        {
            StartupLog.OptionalIntegrationDisabled(startupLogger, warning);
        }

        foreach (var warning in ServerConfig.IgnoredEmptySecretWarnings)
        {
            StartupLog.OptionalSecretIgnored(startupLogger, warning);
        }

        foreach (var databaseKey in (string[])[PlatformStorage.SystemDb, PlatformStorage.AuthDbKey])
        {
            var file = new FileInfo(engine.ResolveDatabasePath(databaseKey));
            if (file.Exists)
            {
                var wal = new FileInfo($"{file.FullName}-wal");
                StartupLog.OpeningPlatformStore(startupLogger, databaseKey, file.Length, wal.Exists ? wal.Length : 0);
            }
        }

        var timeProvider = services.GetRequiredService<TimeProvider>();
        foreach (var initializer in initializers.OrderBy(static item => item.Order))
        {
            var started = timeProvider.GetTimestamp();
            var outcome = await initializer.InitializeServerAsync(cancellationToken);
            var elapsed = timeProvider.GetElapsedTime(started);
            if (elapsed >= SlowStep)
            {
                StartupLog.SlowStep(startupLogger, initializer.GetType().Name, (long)elapsed.TotalMilliseconds);
            }

            var failure = outcome switch
            {
                StartupReady => null,
                StartupFailed failed => $"{failed.Component} failed to initialize: {failed.Reason}",
            };
            if (failure is not null)
            {
                throw new InvalidOperationException(failure);
            }
        }

        if (PlatformStorage.IsSplit)
        {
            var references = await PlatformStorage.FindCrossStoreRefsAsync(engine, cancellationToken);
            var problem = references switch
            {
                CrossStoreRefs { Fields.Count: 0 } => null,
                CrossStoreRefs refs => $"System collections reference Auth fields across databases. Migrate {string.Join(", ", refs.Fields)}.",
                SystemStorageError error => error.Message,
            };
            if (problem is not null)
            {
                throw new InvalidOperationException(problem);
            }
        }

        services.GetRequiredService<ReplicationCoordinator>().Retirement.SealAfterStartup();
        EngineTieringWiring.Wire(
            engine,
            services.GetRequiredService<TieredStorageService>(),
            services.GetRequiredService<BackupStore>(),
            services.GetRequiredService<ReplicationCoordinator>(),
            services.GetRequiredService<SystemStore>(),
            lifetime.ApplicationStopping);

        services.GetRequiredService<AnalyticsStore>();
        services.GetRequiredService<RealtimeAdmission>();
        services.GetRequiredService<ChangeStreamHub>();

        var mailLogger = loggerFactory.CreateLogger(typeof(MailStartupLog).FullName ?? nameof(MailStartupLog));
        MailStartupLog.Report(mailLogger, mailConfig, mailProviders);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        services.GetRequiredService<EdgeHandouts>().Save();
        return Task.CompletedTask;
    }
}
