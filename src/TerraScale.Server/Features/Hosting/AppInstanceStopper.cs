using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

internal sealed class AppInstanceStopper(AppInstanceManager instances) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken) => await instances.ShutdownAsync(cancellationToken);
}
