using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

[assembly: HostingStartup(typeof(TerraScale.E2e.Probe.ServerProbe))]

internal static class StartupHook
{
    public static void Initialize()
    {
    }
}

namespace TerraScale.E2e.Probe
{
    public sealed class ServerProbe : IHostingStartup
    {
        public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(static services =>
        {
            if (Environment.GetEnvironmentVariable("TS_E2E_DNS") is { Length: > 0 } dns)
            {
                services.PostConfigure<HttpClientFactoryOptions>("app-domain-dns", options =>
                    options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new LocalDns(new Uri(dns))));
            }

            if (Environment.GetEnvironmentVariable("TS_E2E_FAULTY_COLLECTION") is { Length: > 0 } collection)
            {
                services.AddHostedService(provider => new FaultyListener(provider.GetRequiredService<DocumentEngine>(), collection));
            }
        });
    }

    internal sealed class LocalDns(Uri resolver) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(resolver, request.RequestUri!.PathAndQuery);
            return base.SendAsync(request, cancellationToken);
        }
    }

    internal sealed class FaultyListener(DocumentEngine engine, string collection) : IHostedLifecycleService
    {
        private IDisposable? _subscription;

        public Task StartingAsync(CancellationToken cancellationToken)
        {
            _subscription = engine.AddLocalCommitListener(Fail);
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken)
        {
            _subscription?.Dispose();
            return Task.CompletedTask;
        }

        private void Fail(CommittedOpBatch batch)
        {
            if (batch.Entries.Any(entry => entry.Collection == collection))
            {
                throw new InvalidOperationException("faulty e2e listener");
            }
        }
    }
}
