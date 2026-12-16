using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public readonly record struct WebhookSweep(string WebhookId);

public readonly record struct ClientSweep(string ClientId);

public readonly record struct ClientDocumentSweep(string DocumentId);

public readonly union RevokedSweep(WebhookSweep, ClientSweep, ClientDocumentSweep);

public readonly union RevokedEraseOutcome(bool, SystemStorageError);

public sealed class RevokedCredentials : IServerInitializer, IDisposable
{
    public const string WebhooksCollection = "webhooks";
    public const string OAuthClientsCollection = "oauth_clients";

    private const int PageSize = 1000;
    private const string ClientPrefix = AuthLedger.FamilyPrefix + AuthLedger.ClientFamilyKeyPrefix;

    private readonly DocumentEngine _engine;
    private readonly ConcurrentDictionary<string, byte> _webhooks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _clients = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<RevokedSweep> _sweeps = Channel.CreateUnbounded<RevokedSweep>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IDisposable[] _subscriptions;

    public RevokedCredentials(DocumentEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _subscriptions =
        [
            engine.AddLocalCommitListener(OnCommitted),
            engine.AddRemoteApplyListener(OnCommitted),
        ];
    }

    int IServerInitializer.Order => 6;

    public int RevokedWebhooks => _webhooks.Count;

    public int RevokedClients => _clients.Count;

    public IAsyncEnumerable<RevokedSweep> ReadSweepsAsync(CancellationToken cancellationToken) =>
        _sweeps.Reader.ReadAllAsync(cancellationToken);

    public ValueTask WhenLoadedAsync(CancellationToken cancellationToken) =>
        _loaded.Task.IsCompletedSuccessfully ? ValueTask.CompletedTask : new ValueTask(_loaded.Task.WaitAsync(cancellationToken));

    public bool IsWebhookRevoked(string webhookId) => _webhooks.ContainsKey(webhookId);

    public bool IsClientRevoked(string clientId) => _clients.ContainsKey(clientId);

    public void Sweep(RevokedSweep sweep) => _sweeps.Writer.TryWrite(sweep);

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        var webhooks = await LoadAsync(AuthLedger.WebhookPrefix, _webhooks, cancellationToken);
        var clients = webhooks ?? await LoadAsync(ClientPrefix, _clients, cancellationToken);
        if ((webhooks ?? clients) is { } failure)
        {
            return new StartupFailed(nameof(RevokedCredentials), failure);
        }

        _loaded.TrySetResult();
        return new StartupReady();
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _sweeps.Writer.TryComplete();
    }

    private async ValueTask<string?> LoadAsync(string prefix, ConcurrentDictionary<string, byte> into, CancellationToken cancellationToken)
    {
        var after = prefix;
        var upper = prefix[..^1] + (char)(prefix[^1] + 1);
        while (true)
        {
            var range = new FilterNode(
                FilterOperator.And,
                Children: [IdBound(FilterOperator.Gt, after), IdBound(FilterOperator.Lt, upper)]);
            var page = await _engine.QueryAsync(
                SystemStore.AuthDb,
                AuthLedger.Collection,
                new QueryRequest(Where: range, Sort: [new SortSpec("id")], Limit: PageSize, IncludeTotal: false),
                cancellationToken);
            switch (page)
            {
                case QueryResponse response:
                    foreach (var row in response.Items)
                    {
                        if (row.Id.StartsWith(prefix, StringComparison.Ordinal))
                        {
                            into.TryAdd(row.Id[prefix.Length..], 0);
                        }
                    }

                    if (response.Items.Count < PageSize)
                    {
                        return null;
                    }

                    after = response.Items[^1].Id;
                    break;
                case CollectionNotFound:
                    return null;
                case EngineValidationFailure v:
                    return v.Message;
                case StorageFailure s:
                    return s.Detail;
            }
        }
    }

    private static FilterNode IdBound(FilterOperator op, string value) =>
        new(op, "id", JsonSerializer.SerializeToElement(value, ServerJson.Options));

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (!PlatformStorage.IsIdentityStore(batch.DatabaseKey))
        {
            return;
        }

        foreach (var entry in batch.Entries)
        {
            if (entry.DocId is not { Length: > 0 } docId || string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
            {
                continue;
            }

            switch (entry.Collection)
            {
                case AuthLedger.Collection when docId.StartsWith(AuthLedger.WebhookPrefix, StringComparison.Ordinal):
                    var webhookId = docId[AuthLedger.WebhookPrefix.Length..];
                    _webhooks.TryAdd(webhookId, 0);
                    Sweep(new WebhookSweep(webhookId));
                    break;
                case AuthLedger.Collection when docId.StartsWith(ClientPrefix, StringComparison.Ordinal):
                    var clientId = docId[ClientPrefix.Length..];
                    _clients.TryAdd(clientId, 0);
                    Sweep(new ClientSweep(clientId));
                    break;
                case WebhooksCollection when _webhooks.ContainsKey(docId):
                    Sweep(new WebhookSweep(docId));
                    break;
                case OAuthClientsCollection when !_clients.IsEmpty:
                    Sweep(new ClientDocumentSweep(docId));
                    break;
            }
        }
    }
}
