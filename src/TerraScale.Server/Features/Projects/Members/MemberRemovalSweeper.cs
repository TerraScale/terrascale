using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public readonly record struct RemovalRecordWritten(string DocId);

public readonly record struct CredentialWritten(string Collection, string DocId);

public readonly record struct RemovalsRescan;

public readonly union MemberRemovalSignal(RemovalRecordWritten, CredentialWritten, RemovalsRescan);

public readonly record struct RemovedMember(string ProjectId, string UserId);

public sealed partial class MemberRemovalSweeper : BackgroundService, IServerInitializer
{
    private const int MaxBatch = 256;

    private readonly AuthLedger _ledger;
    private readonly DocumentEngine _engine;
    private readonly SystemStore _systemStore;
    private readonly ProjectTeamStore _team;
    private readonly MemberCredentialOffboarding _offboarding;
    private readonly ILogger<MemberRemovalSweeper> _logger;
    private readonly Channel<MemberRemovalSignal> _signals = Channel.CreateUnbounded<MemberRemovalSignal>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IDisposable[] _subscriptions;
    private long _revoked;

    public MemberRemovalSweeper(
        DocumentEngine engine,
        AuthLedger ledger,
        SystemStore systemStore,
        ProjectTeamStore team,
        MemberCredentialOffboarding offboarding,
        ILogger<MemberRemovalSweeper> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _ledger = ledger;
        _systemStore = systemStore;
        _team = team;
        _offboarding = offboarding;
        _logger = logger;
        _subscriptions =
        [
            engine.AddLocalCommitListener(OnCommitted),
            engine.AddRemoteApplyListener(OnCommitted),
        ];
    }

    int IServerInitializer.Order => 20;

    public long Revoked => Interlocked.Read(ref _revoked);

    ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        _signals.Writer.TryWrite(new RemovalsRescan());
        return ValueTask.FromResult<StartupOutcome>(new StartupReady());
    }

    public override void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _signals.Writer.TryComplete();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var batch = new List<MemberRemovalSignal>(MaxBatch);
            while (await _signals.Reader.WaitToReadAsync(stoppingToken))
            {
                batch.Clear();
                while (batch.Count < MaxBatch && _signals.Reader.TryRead(out var signal))
                {
                    batch.Add(signal);
                }

                await SweepAsync(batch, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SweepAsync(IReadOnlyList<MemberRemovalSignal> batch, CancellationToken cancellationToken)
    {
        var members = new HashSet<RemovedMember>();
        foreach (var signal in batch)
        {
            try
            {
                members.UnionWith(await ResolveAsync(signal, cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                LogFaulted(_logger, ex);
            }
        }

        foreach (var member in members)
        {
            try
            {
                await ReconcileAsync(member, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                LogFaulted(_logger, ex);
            }
        }
    }

    private async ValueTask<IReadOnlyList<RemovedMember>> ResolveAsync(MemberRemovalSignal signal, CancellationToken cancellationToken) => signal switch
    {
        RemovalRecordWritten written => await RecordedAsync(written.DocId, cancellationToken) is { } member ? [member] : [],
        CredentialWritten credential => await CreatorAsync(credential, cancellationToken) is { } member ? [member] : [],
        RemovalsRescan => await RescanAsync(cancellationToken),
    };

    private async ValueTask<IReadOnlyList<RemovedMember>> RescanAsync(CancellationToken cancellationToken)
    {
        var ids = await _ledger.RemovalIdsAsync(cancellationToken);
        if (ids is SystemStorageError failure)
        {
            LogFailed(_logger, "rescan", failure.Message);
            return [];
        }

        var members = new List<RemovedMember>();
        foreach (var id in ids is IReadOnlySet<string> found ? found : new HashSet<string>())
        {
            if (await RecordedAsync(id, cancellationToken) is { } member)
            {
                members.Add(member);
            }
        }

        return members;
    }

    private async ValueTask<RemovedMember?> RecordedAsync(string docId, CancellationToken cancellationToken) =>
        await _ledger.RemovalByIdAsync(docId, cancellationToken) switch
        {
            MemberRemovalRecord record => new RemovedMember(record.ProjectId, record.UserId),
            MemberRemovalAbsent => null,
            SystemStorageError failure => Failed<RemovedMember>(docId, failure.Message),
        };

    private async ValueTask<RemovedMember?> CreatorAsync(CredentialWritten credential, CancellationToken cancellationToken)
    {
        if (await ReadAsync(credential.Collection, credential.DocId, cancellationToken) is not { } document
            || SystemDocuments.ReadString(document, "project_id") is not { Length: > 0 } projectId)
        {
            return null;
        }

        var userId = string.Equals(credential.Collection, ProjectTeamStore.InvitesCollection, StringComparison.Ordinal)
            ? await UserByEmailAsync(SystemDocuments.ReadString(document, "invited_by"), cancellationToken)
            : await UserOfActorAsync(SystemDocuments.ReadString(document, CredentialAttribution.Field), cancellationToken);
        return userId is { Length: > 0 } creator ? new RemovedMember(projectId, creator) : null;
    }

    private async ValueTask<string?> UserOfActorAsync(string? actor, CancellationToken cancellationToken)
    {
        if (actor is not { Length: > 0 } || !actor.StartsWith(CredentialAttribution.ApiKeyPrefix, StringComparison.Ordinal))
        {
            return actor;
        }

        var key = await ReadAsync(SystemStore.ApiKeysCol, actor[CredentialAttribution.ApiKeyPrefix.Length..], cancellationToken);
        return key is null ? null : SystemDocuments.ReadString(key, CredentialAttribution.Field);
    }

    private async ValueTask<string?> UserByEmailAsync(string? email, CancellationToken cancellationToken)
    {
        if (email is not { Length: > 0 } address)
        {
            return null;
        }

        var found = await _systemStore.FindUserByEmailAsync(address, cancellationToken);
        return found switch
        {
            UserInfo user => user.Id,
            UserNotFound => null,
            SystemStorageError failure => Unreadable<string>("invite", failure.Message),
        };
    }

    private async ValueTask<StoredDocument?> ReadAsync(string collection, string docId, CancellationToken cancellationToken)
    {
        var found = await _engine.GetDocumentAsync(SystemStore.SystemDb, collection, docId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => document,
            DocumentNotFound => null,
            CollectionNotFound => null,
            EngineValidationFailure v => Unreadable<StoredDocument>(docId, v.Message),
            StorageFailure s => Unreadable<StoredDocument>(docId, s.Detail),
        };
    }

    private async ValueTask ReconcileAsync(RemovedMember member, CancellationToken cancellationToken)
    {
        var recorded = await _ledger.RemovalAsync(member.ProjectId, member.UserId, cancellationToken) switch
        {
            MemberRemovalRecord record => record,
            MemberRemovalAbsent => null,
            SystemStorageError failure => Unreadable<MemberRemovalRecord>(member.ProjectId, failure.Message),
        };
        if (recorded is not { } removal || await CutAsync(member, cancellationToken) is not { } cut)
        {
            return;
        }

        var found = await _offboarding.FindAsync(member.ProjectId, member.UserId, cancellationToken);
        if (found is SystemStorageError findFailure)
        {
            LogFailed(_logger, member.ProjectId, findFailure.Message);
            return;
        }

        var revoke = (found is MemberCredentials credentials ? credentials : MemberCredentials.None).CreatedBefore(cut).Split(removal.Keep).Revoke;
        if (revoke.IsEmpty)
        {
            return;
        }

        var revoked = await _offboarding.RevokeAsync(new DefaultHttpContext(), member.ProjectId, member.UserId, revoke, cancellationToken) switch
        {
            MemberOffboardingApplied applied => applied.Revoked.Count,
            SystemStorageError failure => Failed<int>(member.ProjectId, failure.Message),
        };
        if (revoked is > 0 and var count)
        {
            Interlocked.Add(ref _revoked, count);
            LogRevoked(_logger, count, member.UserId, member.ProjectId);
        }
    }

    private async ValueTask<DateTimeOffset?> CutAsync(RemovedMember member, CancellationToken cancellationToken)
    {
        var owner = await _systemStore.GetProjectAsync(member.ProjectId, cancellationToken) switch
        {
            ProjectInfo project => project.OwnerId,
            SystemNotFound => null,
            SystemStorageError failure => Unreadable<string>(member.ProjectId, failure.Message),
        };
        if (owner is null || string.Equals(owner, member.UserId, StringComparison.Ordinal))
        {
            return null;
        }

        var membership = await _team.GetMembershipAsync(member.ProjectId, member.UserId, cancellationToken);
        return membership switch
        {
            ProjectMembership regranted => regranted.CreatedAt,
            ProjectNonMember => DateTimeOffset.MaxValue,
            SystemStorageError failure => Failed<DateTimeOffset>(member.ProjectId, failure.Message),
        };
    }

    private T? Unreadable<T>(string subject, string reason)
        where T : class
    {
        LogFailed(_logger, subject, reason);
        return null;
    }

    private T? Failed<T>(string subject, string reason)
        where T : struct
    {
        LogFailed(_logger, subject, reason);
        return null;
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, DocumentEngine.SystemDatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        foreach (var entry in batch.Entries)
        {
            if (entry.DocId is not { Length: > 0 } docId || string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
            {
                continue;
            }

            var created = entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpsert;
            switch (entry.Collection)
            {
                case AuthLedger.Collection when AuthLedger.IsRemovalRecord(docId):
                    _signals.Writer.TryWrite(new RemovalRecordWritten(docId));
                    break;
                case WebhookStore.WebhooksCollection:
                case SystemStore.ApiKeysCol or AuthStore.OAuthClientsCol or ProjectTeamStore.InvitesCollection when created:
                    _signals.Writer.TryWrite(new CredentialWritten(entry.Collection, docId));
                    break;
            }
        }
    }

    [LoggerMessage(EventId = 7321, Level = LogLevel.Information, Message = "Revoked {Count} credentials that removed member {UserId} created in project {ProjectId} before the removal reached this node")]
    private static partial void LogRevoked(ILogger logger, int count, string userId, string projectId);

    [LoggerMessage(EventId = 7322, Level = LogLevel.Warning, Message = "Could not check {Subject} for credentials of a removed member; the next removal or credential write retries: {Reason}")]
    private static partial void LogFailed(ILogger logger, string subject, string reason);

    [LoggerMessage(EventId = 7323, Level = LogLevel.Error, Message = "Revoking credentials of a removed member failed unexpectedly; the next removal or credential write retries")]
    private static partial void LogFaulted(ILogger logger, Exception exception);
}
