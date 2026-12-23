using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public sealed class RemovedConsoleActionEndpoint : EndpointWithoutRequest<DatastarResponse>
{
    public const string Message = "The console was updated. Reload to continue.";

    public override void Configure()
    {
        Post("/app/_/{**rest}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        return ValueTask.FromResult(DashboardResponses.Toast(DashboardTones.Warn, Message, "Console updated"));
    }
}
