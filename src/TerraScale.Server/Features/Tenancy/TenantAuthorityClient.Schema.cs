using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed partial class TenantAuthorityClient
{
    public const string SchemaBatchPath = "internal/tenancy/schema-batch";

    public const string OwnedRolloutPath = "internal/tenancy/owned-rollout";

    internal ValueTask<SchemaRolloutResult> SendRolloutAsync(PeerDescriptor peer, OwnedSchemaRollout rollout, CancellationToken ct) =>
        SendSchemaAsync(peer, OwnedRolloutPath, rollout, rollout.ProjectId, ct);

    internal ValueTask<SchemaRolloutResult> SendBatchAsync(PeerDescriptor peer, RegionalSchemaBatch batch, CancellationToken ct) =>
        SendSchemaAsync(peer, SchemaBatchPath, batch, batch.ProjectId, ct);

    private async ValueTask<SchemaRolloutResult> SendSchemaAsync<T>(PeerDescriptor peer, string path, T body, string projectId, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2), _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{peer.Url}/{path}", UriKind.Absolute));
            request.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _replication.PeerSecretValue);
            request.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _replication.NodeId);
            request.Content = JsonContent.Create(body, options: ServerJson.Options);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.IsSuccessStatusCode
                && await response.Content.ReadFromJsonAsync<SchemaRolloutResult>(ServerJson.Options, linked.Token) is { Items: not null } result)
            {
                await _coordinator.PullSystemFromPeerAsync(peer.Node, linked.Token);
                return result;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            LogUnreachable(_logger, path, projectId, peer.Node, ex.Message);
        }

        return new SchemaRolloutResult([]);
    }
}
