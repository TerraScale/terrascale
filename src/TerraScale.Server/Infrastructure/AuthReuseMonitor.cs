using System.Text.Json;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class AuthReuseMonitor : BackgroundService
{
    private static readonly TimeSpan IssuerRefreshInterval = TimeSpan.FromHours(12);

    private readonly AuthLedger _ledger;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AuthReuseMonitor> _logger;
    private readonly Channel<string> _pending = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IDisposable _subscription;

    public AuthReuseMonitor(DocumentEngine engine, AuthLedger ledger, TimeProvider timeProvider, ILogger<AuthReuseMonitor> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _ledger = ledger;
        _timeProvider = timeProvider;
        _logger = logger;
        _subscription = engine.AddRemoteApplyListener(OnRemoteApplied);
    }

    public override void Dispose()
    {
        _subscription.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ResolveBacklogAsync(stoppingToken);
            var refresh = RefreshIssuerAsync(stoppingToken);
            await foreach (var tokenHash in _pending.Reader.ReadAllAsync(stoppingToken))
            {
                await ResolveAsync(tokenHash, stoppingToken);
            }

            await refresh;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private void OnRemoteApplied(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, DocumentEngine.SystemDatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        foreach (var entry in batch.Entries)
        {
            if (!string.Equals(entry.Collection, AuthLedger.Collection, StringComparison.Ordinal)
                || entry.Kind == OpLogKinds.DocumentDelete
                || entry.DocId is not { } docId)
            {
                continue;
            }

            if (AuthLedger.RedemptionTokenHash(docId) is { } tokenHash)
            {
                _pending.Writer.TryWrite(tokenHash);
            }
            else if (ReadSubject(entry.Payload) is { } issuer && _ledger.ConflictingIssuer(docId, issuer) is { } conflicting)
            {
                LogIssuerConflict(_logger, conflicting, entry.OriginNode);
            }
        }
    }

    private async Task ResolveBacklogAsync(CancellationToken cancellationToken)
    {
        var scanned = await _ledger.ReusedTokenHashesAsync(cancellationToken);
        switch (scanned)
        {
            case IReadOnlyList<string> hashes:
                foreach (var tokenHash in hashes)
                {
                    await ResolveAsync(tokenHash, cancellationToken);
                }

                break;
            case SystemStorageError failure:
                LogScanFailed(_logger, failure.Message);
                break;
        }
    }

    private async Task ResolveAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var resolved = await _ledger.ResolveReuseAsync(tokenHash, cancellationToken);
        switch (resolved)
        {
            case ReuseDetected reuse:
                LogReuse(_logger, reuse.Redemptions, reuse.Revoked);
                break;
            case SingleRedemption:
                break;
            case SystemStorageError failure:
                LogResolveFailed(_logger, failure.Message);
                break;
        }
    }

    private async Task RefreshIssuerAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(IssuerRefreshInterval, _timeProvider);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (await _ledger.WriteAsync([_ledger.DeclareIssuer()], cancellationToken) is { } failure)
            {
                LogResolveFailed(_logger, failure.Message);
            }
        }
    }

    private static string? ReadSubject(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("subject", out var subject)
                && subject.ValueKind == JsonValueKind.String
                    ? subject.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(EventId = 7301, Level = LogLevel.Warning, Message = "Single-use token redeemed {Redemptions} times across nodes; revoked descendants: {Revoked}")]
    private static partial void LogReuse(ILogger logger, int redemptions, bool revoked);

    [LoggerMessage(EventId = 7302, Level = LogLevel.Error, Message = "Auth ledger reuse resolution failed: {Reason}")]
    private static partial void LogResolveFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7303, Level = LogLevel.Error, Message = "Auth ledger startup reuse scan failed: {Reason}")]
    private static partial void LogScanFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7304, Level = LogLevel.Critical, Message = "Node {Origin} declares OIDC issuer {Issuer}, which differs from this node's; set TS_OIDC_ISSUER to one shared value on every node")]
    private static partial void LogIssuerConflict(ILogger logger, string issuer, string origin);
}
