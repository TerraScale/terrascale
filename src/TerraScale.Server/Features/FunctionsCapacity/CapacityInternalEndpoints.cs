using System.Globalization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Functions.Capacity;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.FunctionsCapacity;

public sealed record CapacitySlowdownRequest(double AddedMs);

public sealed class CapacityTestRunEndpoint(IServiceProvider services) : Endpoint<CapacityTestInvocation, IResult>
{
    public override void Configure()
    {
        Post("/internal/functions-capacity/test/run");
        AuthenticateInHandler();
        Tags("Health");
        Metadata(new ExcludeFromDescriptionAttribute(), CapacityTestRoute.Instance);
        Produces<CapacityTestResult>();
    }

    public override async ValueTask<IResult> HandleAsync(CapacityTestInvocation request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CapacityInternalAccess.Check(HttpContext, services) is { } denied)
        {
            return denied;
        }

        var result = await services.GetRequiredService<CapacityTestRunner>().RunAsync(request, cancellationToken);
        if (result.RetryAfterSeconds > 0)
        {
            HttpContext.Response.Headers[HeaderNames.RetryAfter] = Math.Ceiling(result.RetryAfterSeconds).ToString(CultureInfo.InvariantCulture);
        }

        return Results.Json(result, ServerJson.Options, statusCode: result.HttpStatus);
    }
}

public sealed class CapacityTestDeliverEndpoint(IServiceProvider services) : Endpoint<CapacityTestInvocation, IResult>
{
    public override void Configure()
    {
        Post("/internal/functions-capacity/test/deliveries");
        AuthenticateInHandler();
        Tags("Health");
        Metadata(new ExcludeFromDescriptionAttribute(), CapacityTestRoute.Instance);
        Produces<CapacityTestDelivery>(StatusCodes.Status202Accepted);
    }

    public override ValueTask<IResult> HandleAsync(CapacityTestInvocation request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ValueTask.FromResult(CapacityInternalAccess.Check(HttpContext, services)
            ?? Results.Json(services.GetRequiredService<CapacityTestRunner>().Deliver(request), ServerJson.Options, statusCode: StatusCodes.Status202Accepted));
    }
}

public sealed class CapacityTestDeliveryEndpoint(IServiceProvider services) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/internal/functions-capacity/test/deliveries/{id}");
        AuthenticateInHandler();
        Tags("Health");
        Metadata(new ExcludeFromDescriptionAttribute(), CapacityTestRoute.Instance);
        Produces<CapacityTestDelivery>();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(CapacityInternalAccess.Check(HttpContext, services)
            ?? (services.GetRequiredService<CapacityTestRunner>().Delivery(AuthHttp.RouteValue(HttpContext, "id")) is { } delivery
                ? Results.Json(delivery, ServerJson.Options)
                : CapacityInternalAccess.NotFound()));
}

public sealed class CapacityTestSlowdownEndpoint(IServiceProvider services) : Endpoint<CapacitySlowdownRequest, IResult>
{
    public override void Configure()
    {
        Put("/internal/functions-capacity/test/slowdown");
        AuthenticateInHandler();
        Tags("Health");
        Metadata(new ExcludeFromDescriptionAttribute(), CapacityTestRoute.Instance);
        Produces(StatusCodes.Status204NoContent);
    }

    public override ValueTask<IResult> HandleAsync(CapacitySlowdownRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CapacityInternalAccess.Check(HttpContext, services) is { } denied)
        {
            return ValueTask.FromResult(denied);
        }

        services.GetRequiredService<DatabaseLatency>().AddedMilliseconds = Math.Clamp(request.AddedMs, 0, 10_000);
        return ValueTask.FromResult(Results.NoContent());
    }
}

internal static class CapacityInternalAccess
{
    internal static IResult NotFound() => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", "Not found.");

    internal static IResult? Check(HttpContext context, IServiceProvider services)
    {
        return services.GetService<PeerAuth>() is { } peerAuth && peerAuth.Verify(context) is PeerAuthorized
            ? null
            : RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Peer credentials are required.");
    }
}
