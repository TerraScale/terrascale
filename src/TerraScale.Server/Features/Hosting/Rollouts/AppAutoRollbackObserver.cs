using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;

namespace TerraScale.Server.Features.Hosting.Rollouts;

internal sealed class AppAutoRollbackObserver(AppCallWindowTracker tracker) : IAppCallObserver
{
    public void Observe(AppCallMeasure measure)
    {
        if (measure is null || measure.Trigger == AppTrigger.Preflight || string.IsNullOrEmpty(measure.Version))
        {
            return;
        }

        tracker.Record(measure.Key, measure.Version, measure.Status, measure.ErrorCode);
    }
}
