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

public readonly record struct ScheduledRetry;

public readonly union MemberRemovalSignal(RemovalRecordWritten, CredentialWritten, RemovalsRescan, ScheduledRetry);

public readonly record struct RemovedMember(string ProjectId, string UserId);

public sealed partial class MemberRemovalSweeper : BackgroundService, IServerInitializer
{
    private const int MaxBatch = 256;
    private const int MaxRetryShift = 9;
    private const string InvitedByField = "invited_by";

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);

    private readonly AuthLedger _ledger;
    private readonly DocumentEngine _engine;
    private readonly SystemStore _systemStore;
    private readonly ProjectTeamStore _team;
    private readonly MemberCredentialOffboarding _offboarding;
    private readonly TimeProvider _time;
    private readonly ILogger<MemberRemovalSweeper> _logger;
    private readonly Channel<MemberRemovalSignal> _signals = Channel.CreateUnbounded<MemberRemovalSignal>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IDisposable[] _subscriptions;
    private readonly HashSet<RemovedMember> _failedMembers = [];
    private bool _rescanNeeded;
    private bool _memberFailed;
    private bool _retryScheduled;
    private int _retries;

    public MemberRemovalSweeper(
        DocumentEngine engine,
        AuthLedger ledger,
        SystemStore systemStore,
        ProjectTeamStore team,
        MemberCredentialOffboarding offboarding,
        TimeProvider time,
        ILogger<MemberRemovalSweeper> logger)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _ledger = ledger;
        _systemStore = systemStore;
        _team = team;
        _offboarding = offboarding;
        _time = time;
        _logger = logger;
        _subscriptions =
        [
            engine.AddLocalCommitListener(OnCommitted),
            engine.AddRemoteApplyListener(OnCommitted),
        ];
    }

    int IServerInitializer.Order => 20;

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

                if (batch.Any(static signal => signal is ScheduledRetry))
                {
                    _retryScheduled = false;
                }

                await SweepAsync(batch, stoppingToken);
                ScheduleRetry(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SweepAsync(IReadOnlyList<MemberRemovalSignal> batch, CancellationToken cancellationToken)
    {
        var members = new HashSet<RemovedMember>();
        var fullRescan = batch.Any(static signal => signal is RemovalsRescan);
        if (fullRescan)
        {
            _rescanNeeded = false;
            _failedMembers.Clear();
        }
        else if (batch.Any(static signal => signal is ScheduledRetry))
        {
            if (_rescanNeeded)
            {
                fullRescan = true;
                _rescanNeeded = false;
                _failedMembers.Clear();
            }
            else
            {
                members.UnionWith(_failedMembers);
                _failedMembers.Clear();
            }
        }

        if (fullRescan)
        {
            try
            {
                members.UnionWith(await RescanAsync(cancellationToken));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                _rescanNeeded = true;
                LogFaulted(_logger, ex);
            }
        }

        foreach (var signal in batch)
        {
            try
            {
                members.UnionWith(await ResolveAsync(signal, cancellationToken));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                _rescanNeeded = true;
                LogFaulted(_logger, ex);
            }
        }

        foreach (var member in members)
        {
            _memberFailed = false;
            try
            {
                await ReconcileAsync(member, cancellationToken);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                _memberFailed = true;
                LogFaulted(_logger, ex);
            }

            if (_memberFailed)
            {
                _failedMembers.Add(member);
            }
            else
            {
                _failedMembers.Remove(member);
            }
        }
    }

    private async ValueTask<IReadOnlyList<RemovedMember>> ResolveAsync(MemberRemovalSignal signal, CancellationToken cancellationToken) => signal switch
    {
        RemovalRecordWritten written => await RecordedAsync(written.DocId, cancellationToken) is { } member ? [member] : [],
        CredentialWritten credential => await CreatorAsync(credential, cancellationToken) is { } member ? [member] : [],
        RemovalsRescan => [],
        ScheduledRetry => [],
    };

    private async ValueTask<IReadOnlyList<RemovedMember>> RescanAsync(CancellationToken cancellationToken) =>
        await _ledger.RemovalIdsAsync(cancellationToken) switch
        {
            IReadOnlySet<string> found => await ResolveRemovalIdsAsync(found, cancellationToken),
            SystemStorageError failure => FailRescanList("rescan", failure.Message),
        };

    private async ValueTask<IReadOnlyList<RemovedMember>> ResolveRemovalIdsAsync(IReadOnlySet<string> ids, CancellationToken cancellationToken)
    {
        var members = new List<RemovedMember>(ids.Count);
        foreach (var id in ids)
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
            SystemStorageError failure => FailRescanValue<RemovedMember>(docId, failure.Message),
        };

    private async ValueTask<RemovedMember?> CreatorAsync(CredentialWritten credential, CancellationToken cancellationToken)
    {
        if (await ReadAsync(credential.Collection, credential.DocId, cancellationToken) is not { } document
            || SystemDocuments.ReadString(document, "project_id") is not { Length: > 0 } projectId)
        {
            return null;
        }

        var invite = string.Equals(credential.Collection, ProjectTeamStore.InvitesCollection, StringComparison.Ordinal);
        var userId = CredentialAuthor.Read(document, invite ? InvitedByField : CredentialAttribution.Field) is { } author
            ? author.User
            : invite
                ? await UserByEmailAsync(SystemDocuments.ReadString(document, InvitedByField), cancellationToken)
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
            SystemStorageError failure => FailRescan<string>("invite", failure.Message),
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
            EngineValidationFailure v => FailRescan<StoredDocument>(docId, v.Message),
            StorageFailure s => FailRescan<StoredDocument>(docId, s.Detail),
        };
    }

    private async ValueTask ReconcileAsync(RemovedMember member, CancellationToken cancellationToken)
    {
        var recorded = await _ledger.RemovalAsync(member.ProjectId, member.UserId, cancellationToken) switch
        {
            MemberRemovalRecord record => record,
            MemberRemovalAbsent => null,
            SystemStorageError failure => FailMember<MemberRemovalRecord>(member.ProjectId, failure.Message),
        };
        if (recorded is not { } removal || await IsMemberAsync(member, cancellationToken) is not { } stillMember)
        {
            return;
        }

        var credentials = await _offboarding.FindAsync(member.ProjectId, member.UserId, cancellationToken) switch
        {
            MemberCredentials located => located,
            SystemStorageError findFailure => FailMember<MemberCredentials>(member.ProjectId, findFailure.Message),
        };
        if (credentials is null || credentials.IsEmpty || await DeniedGrantsAsync(member, credentials, cancellationToken) is not { } denied)
        {
            return;
        }

        var revoke = credentials
            .Only(id => credentials.Authors.TryGetValue(id, out var author) ? (author.GrantId is { } grant ? denied.Contains(grant) : !stillMember) : !stillMember)
            .Split(removal.Keep)
            .Revoke;
        if (revoke.IsEmpty)
        {
            return;
        }

        var revoked = await _offboarding.RevokeAsync(new DefaultHttpContext(), member.ProjectId, member.UserId, revoke, cancellationToken) switch
        {
            MemberOffboardingApplied applied => applied.Revoked.Count,
            SystemStorageError failure => FailMemberValue<int>(member.ProjectId, failure.Message),
        };
        if (revoked is > 0 and var count)
        {
            LogRevoked(_logger, count, member.UserId, member.ProjectId);
        }
    }

    private async ValueTask<bool?> IsMemberAsync(RemovedMember member, CancellationToken cancellationToken)
    {
        var owner = await _systemStore.GetProjectAsync(member.ProjectId, cancellationToken) switch
        {
            ProjectInfo project => project.OwnerId,
            SystemNotFound => null,
            SystemStorageError failure => FailMember<string>(member.ProjectId, failure.Message),
        };
        if (owner is null || string.Equals(owner, member.UserId, StringComparison.Ordinal))
        {
            return null;
        }

        return await _team.GetMembershipAsync(member.ProjectId, member.UserId, cancellationToken) switch
        {
            ProjectMembership => true,
            ProjectNonMember => false,
            SystemStorageError failure => FailMemberValue<bool>(member.ProjectId, failure.Message),
        };
    }

    private async ValueTask<IReadOnlySet<string>?> DeniedGrantsAsync(RemovedMember member, MemberCredentials credentials, CancellationToken cancellationToken)
    {
        string[] grants = [.. credentials.Authors.Values.Select(static author => author.GrantId).OfType<string>().Distinct(StringComparer.Ordinal)];
        if (grants.Length == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return await _ledger.DeniedGrantsAsync(grants, cancellationToken) switch
        {
            IReadOnlySet<string> denied => denied,
            SystemStorageError failure => FailMember<IReadOnlySet<string>>(member.ProjectId, failure.Message),
        };
    }

    private void ScheduleRetry(CancellationToken stoppingToken)
    {
        if (!_rescanNeeded && _failedMembers.Count == 0)
        {
            _retries = 0;
            return;
        }

        if (_retryScheduled)
        {
            return;
        }

        var delay = TimeSpan.FromTicks(Math.Min(LastRetry.Ticks, FirstRetry.Ticks << Math.Min(_retries, MaxRetryShift)));
        _retries++;
        _retryScheduled = true;
        LogRetrying(_logger, delay.TotalSeconds);
        _ = RetryAfterAsync(delay, stoppingToken);
    }

    private async Task RetryAfterAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, _time, stoppingToken);
            _signals.Writer.TryWrite(new ScheduledRetry());
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private IReadOnlyList<RemovedMember> FailRescanList(string subject, string reason)
    {
        _rescanNeeded = true;
        LogFailed(_logger, subject, reason);
        return [];
    }

    private T? FailRescan<T>(string subject, string reason)
        where T : class
    {
        _rescanNeeded = true;
        LogFailed(_logger, subject, reason);
        return null;
    }

    private T? FailRescanValue<T>(string subject, string reason)
        where T : struct
    {
        _rescanNeeded = true;
        LogFailed(_logger, subject, reason);
        return null;
    }

    private T? FailMember<T>(string subject, string reason)
        where T : class
    {
        _memberFailed = true;
        LogFailed(_logger, subject, reason);
        return null;
    }

    private T? FailMemberValue<T>(string subject, string reason)
        where T : struct
    {
        _memberFailed = true;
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

    [LoggerMessage(EventId = 7322, Level = LogLevel.Warning, Message = "Could not check {Subject} for credentials of a removed member: {Reason}")]
    private static partial void LogFailed(ILogger logger, string subject, string reason);

    [LoggerMessage(EventId = 7323, Level = LogLevel.Error, Message = "Revoking credentials of a removed member failed unexpectedly")]
    private static partial void LogFaulted(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7324, Level = LogLevel.Warning, Message = "Checking removed members for credentials failed; retrying in {Seconds} s")]
    private static partial void LogRetrying(ILogger logger, double seconds);
}
