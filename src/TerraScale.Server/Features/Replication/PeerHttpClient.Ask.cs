using System.Net.Http.Json;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class PeerHttpClient
{
    internal ValueTask<long?> RequestOperationsAsync(PeerDescriptor peer, OperationTransfer request, CancellationToken ct) =>
        AskAsync<OperationTransfer, long>(peer, TransferOperationsEndpoint.Path, request, ct);

    internal ValueTask<bool?> StartCertificateCheckAsync(PeerDescriptor peer, CertificateCheck request, CancellationToken ct) =>
        AskAsync<CertificateCheck, bool>(peer, StartCertificateCheckEndpoint.Path, request, ct);

    private async ValueTask<TAnswer?> AskAsync<TRequest, TAnswer>(PeerDescriptor peer, string path, TRequest request, CancellationToken ct)
        where TAnswer : struct
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var message = CreateRequest(HttpMethod.Post, peer, path);
            message.Headers.AcceptEncoding.Clear();
            message.Content = JsonContent.Create(request, options: ServerJson.Options);
            using var response = await _http.SendAsync(message, timeout.Token);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<TAnswer>(ServerJson.Options, timeout.Token)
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
