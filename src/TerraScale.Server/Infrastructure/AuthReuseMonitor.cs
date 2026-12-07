using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class AuthReuseMonitor : BackgroundService
{
    private static readonly TimeSpan IssuerCheckInterval = TimeSpan.FromMinutes(1);

    private readonly AuthLedger _ledger;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AuthReuseMonitor> _logger;
    private readonly Channel<string> _pending = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<bool> _issuerChanged = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly IDisposable _subscription;
    private string _lastIssuerVerdict = string.Empty;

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
            var issuer = WatchIssuerAsync(stoppingToken);
            await ResolveBacklogAsync(stoppingToken);
            await foreach (var tokenHash in _pending.Reader.ReadAllAsync(stoppingToken))
            {
                await ResolveAsync(tokenHash, stoppingToken);
            }

            await issuer;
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
            else if (AuthLedger.IsIssuerDeclaration(docId))
            {
                _issuerChanged.Writer.TryWrite(true);
            }
        }
    }

    private async Task WatchIssuerAsync(CancellationToken cancellationToken)
    {
        var refreshDue = _timeProvider.GetUtcNow().Add(AuthLedger.IssuerRefreshInterval);
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_timeProvider.GetUtcNow() >= refreshDue)
            {
                refreshDue = _timeProvider.GetUtcNow().Add(AuthLedger.IssuerRefreshInterval);
                if (await _ledger.DeclareIssuerAsync(cancellationToken) is { } failure)
                {
                    LogResolveFailed(_logger, failure.Message);
                }
            }

            Report(await _ledger.EvaluateIssuerAsync(cancellationToken));
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(IssuerCheckInterval);
            try
            {
                await _issuerChanged.Reader.ReadAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    private void Report(IssuerVerdict verdict)
    {
        var key = verdict switch
        {
            IssuerConsistent => "consistent",
            IssuerConflict conflict => $"{conflict.OwnNewer}|{conflict.OtherIssuer}|{conflict.OtherNode}",
            SystemStorageError failure => "error|" + failure.Message,
        };
        if (string.Equals(key, _lastIssuerVerdict, StringComparison.Ordinal))
        {
            return;
        }

        _lastIssuerVerdict = key;
        switch (verdict)
        {
            case IssuerConsistent:
                LogIssuerConsistent(_logger);
                break;
            case IssuerConflict { OwnNewer: true } conflict:
                LogIssuerBlocked(_logger, conflict.OtherNode, conflict.OtherIssuer);
                break;
            case IssuerConflict conflict:
                LogIssuerNewerElsewhere(_logger, conflict.OtherNode, conflict.OtherIssuer);
                break;
            case SystemStorageError failure:
                LogResolveFailed(_logger, failure.Message);
                break;
        }
    }

    private async Task ResolveBacklogAsync(CancellationToken cancellationToken)
    {
        var scanned = await _ledger.ReusedTokenHashesAsync(cancellationToken);
        switch (scanned)
        {
            case RedemptionScan scan:
                if (scan.Capped)
                {
                    LogScanCapped(_logger, scan.ScannedRows);
                }

                foreach (var tokenHash in scan.Reused)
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

    [LoggerMessage(EventId = 7301, Level = LogLevel.Warning, Message = "Single-use token redeemed {Redemptions} times; revoked descendants: {Revoked}")]
    private static partial void LogReuse(ILogger logger, int redemptions, bool revoked);

    [LoggerMessage(EventId = 7302, Level = LogLevel.Error, Message = "Auth ledger work failed: {Reason}")]
    private static partial void LogResolveFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7303, Level = LogLevel.Error, Message = "Auth ledger startup reuse scan failed: {Reason}")]
    private static partial void LogScanFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7304, Level = LogLevel.Critical, Message = "Node {Other} declared OIDC issuer {Issuer} before this node declared a different one; this node reports not ready until TS_OIDC_ISSUER matches on every node")]
    private static partial void LogIssuerBlocked(ILogger logger, string other, string issuer);

    [LoggerMessage(EventId = 7305, Level = LogLevel.Error, Message = "Auth ledger startup reuse scan stopped at its cap of {Rows} redemption rows; reuse among later rows is found only when their rows arrive")]
    private static partial void LogScanCapped(ILogger logger, int rows);

    [LoggerMessage(EventId = 7306, Level = LogLevel.Warning, Message = "Node {Other} declared a different OIDC issuer {Issuer} after this node; that node reports not ready until TS_OIDC_ISSUER matches on every node")]
    private static partial void LogIssuerNewerElsewhere(ILogger logger, string other, string issuer);

    [LoggerMessage(EventId = 7307, Level = LogLevel.Information, Message = "Every live node declares the same OIDC issuer")]
    private static partial void LogIssuerConsistent(ILogger logger);
}
