using System.Globalization;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Local;

public sealed class LocalServerSeed(LocalServerOptions options, SystemStore systemStore, BillingStore billing, IHostApplicationLifetime lifetime) : IServerInitializer
{
    int IServerInitializer.Order => 100;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        if (await systemStore.EnsureLocalProjectAsync(options, cancellationToken) is { } failure)
        {
            return new StartupFailed("local project", failure.Message);
        }

        var plan = await billing.SetProjectPlanOverrideAsync(LocalServerOptions.ProjectId, BillingStore.PlatformPlanSlug, LocalServerOptions.OwnerId, null, cancellationToken);
        var problem = plan switch
        {
            ProjectPlanOverrideInfo => null,
            BillingNotFound missing => missing.Message,
            ProjectPlanConflict conflict => conflict.Message,
            ProjectPlanInvalid invalid => invalid.Message,
            BillingStorageError error => error.Message,
        };
        if (problem is not null)
        {
            return new StartupFailed("local project plan", problem);
        }

        lifetime.ApplicationStarted.Register(() => Console.WriteLine(
            $"TerraScale is running at http://127.0.0.1:{options.Port.ToString(CultureInfo.InvariantCulture)}\nproject {LocalServerOptions.ProjectId}\nkey     {options.ApiKey}\ndata    {options.DataDirectory}{(options.TemporaryData ? " (removed at the end)" : string.Empty)}"));
        return new StartupReady();
    }
}
