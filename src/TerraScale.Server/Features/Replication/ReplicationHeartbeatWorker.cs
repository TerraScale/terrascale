using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationHeartbeatWorker(
    DocumentEngine engine,
    ServerConfig config,
    TimeProvider timeProvider,
    ILogger<ReplicationHeartbeatWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        var id = AnalyticsRollupStore.DocumentNode(config.Node);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var written = await engine.UpsertDocumentAsync(SystemStore.SystemDb, ReplicationLatencyTracker.Collection, id, Beat(), stoppingToken);
            var failure = written switch
            {
                StoredDocument => null,
                CollectionNotFound nf => $"collection '{nf.Name}' is missing",
                DocumentNotFound dnf => $"heartbeat '{dnf.Id}' vanished",
                EngineValidationFailure v => v.Message,
                UniqueConstraintFailure u => u.ToString(),
                ForeignKeyFailure fk => fk.Detail,
                StorageFailure s => s.Detail,
            };
            if (failure is not null)
            {
                LogBeatFailed(logger, failure);
            }
        }
    }

    private JsonElement Beat()
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("node_id", config.Node);
            writer.WriteString("region", config.Region);
            writer.WriteNumber("beat_at", timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    [LoggerMessage(EventId = 7750, Level = LogLevel.Warning, Message = "Replication heartbeat write failed: {Outcome}")]
    private static partial void LogBeatFailed(ILogger logger, string outcome);
}
