using System.Net.Http.Json;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class PeerHttpClient
{
    internal async ValueTask<long?> RequestOperationsAsync(PeerDescriptor peer, OperationTransfer request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var message = CreateRequest(HttpMethod.Post, peer, TransferOperationsEndpoint.Path);
            message.Headers.AcceptEncoding.Clear();
            message.Content = JsonContent.Create(request, options: ServerJson.Options);
            using var response = await _http.SendAsync(message, timeout.Token);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<long>(ServerJson.Options, timeout.Token)
                : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
