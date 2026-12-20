using TerraScale.Hosting;
using TerraScale.Server.Features.Webhooks;

namespace TerraScale.Server.Features.Hosting;

internal sealed class AppAuthBackchannel(AppAuthLogouts outbox, AppAuthLogoutSignal signal, AppAuth auth, TimeProvider time, WebhookSsrfGuard? guard = null)
    : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);
    private const int Workers = 4;

    private readonly HttpClient? _http = guard is null ? null : new HttpClient(guard.CreateHandler()) { Timeout = TimeSpan.FromSeconds(5) };

    public override void Dispose()
    {
        _http?.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_http is null)
        {
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var batch = await outbox.LeaseAsync(stoppingToken);
                await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = Workers, CancellationToken = stoppingToken },
                    async (pending, ct) => await DeliverAsync(_http, pending, ct));
                if (batch.Count < AppAuthLogouts.Batch)
                {
                    await signal.WaitAsync(Poll, time, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask DeliverAsync(HttpClient http, PendingLogout pending, CancellationToken ct)
    {
        var prepared = await auth.PrepareLogoutAsync(pending, ct);
        if (prepared is not AppAuthLogoutDelivery delivery)
        {
            await (prepared switch
            {
                AppAuthLogoutSkipped => outbox.CompleteAsync(pending, ct),
                HostingError or AppAuthLogoutDelivery => outbox.RetryAsync(pending, ct),
            });
            return;
        }

        if (guard?.ParseUrl(delivery.Uri.AbsoluteUri) is not SsrfAllowed)
        {
            await outbox.CompleteAsync(pending, ct);
            return;
        }

        await ((await PostAsync(http, delivery, ct)) ? outbox.CompleteAsync(pending, ct) : outbox.RetryAsync(pending, ct));
    }

    private static async Task<bool> PostAsync(HttpClient http, AppAuthLogoutDelivery delivery, CancellationToken ct)
    {
        try
        {
            using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("logout_token", delivery.LogoutToken)]);
            using var response = await http.PostAsync(delivery.Uri, content, ct);
            var status = (int)response.StatusCode;
            return response.IsSuccessStatusCode || status is >= 400 and < 500 and not 408 and not 429;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
