using System.Threading.Channels;
using TerraScale.Hosting;
using TerraScale.Server.Features.Webhooks;

namespace TerraScale.Server.Features.Hosting;

internal sealed class AppAuthBackchannel(TimeProvider time, WebhookSsrfGuard? guard = null) : BackgroundService, IAppAuthLogoutSink
{
    private const int Capacity = 4096;
    private const int Workers = 4;
    private static readonly TimeSpan[] Backoff = [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)];

    private readonly Channel<AppAuthLogoutDelivery> _queue = Channel.CreateBounded<AppAuthLogoutDelivery>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest });

    private readonly HttpClient? _http = guard is null ? null : new HttpClient(guard.CreateHandler()) { Timeout = TimeSpan.FromSeconds(5) };

    public void Enqueue(AppAuthLogoutDelivery delivery) => _queue.Writer.TryWrite(delivery);

    public override void Dispose()
    {
        _http?.Dispose();
        base.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => WorkAsync(stoppingToken)));

    private async Task WorkAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var delivery in _queue.Reader.ReadAllAsync(ct))
            {
                await DeliverAsync(delivery, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task DeliverAsync(AppAuthLogoutDelivery delivery, CancellationToken ct)
    {
        if (_http is null || guard?.ParseUrl(delivery.Uri) is not SsrfAllowed)
        {
            return;
        }

        foreach (var wait in Backoff)
        {
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, time, ct);
            }

            try
            {
                using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("logout_token", delivery.LogoutToken)]);
                using var response = await _http.PostAsync(new Uri(delivery.Uri), content, ct);
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode || status is >= 400 and < 500 and not 408 and not 429)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }
    }
}
