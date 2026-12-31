using Microsoft.AspNetCore.Routing;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth.Device;

public sealed record DeviceCodeRequest(string Client, string DeviceName);
public sealed record DeviceTokenRequest(string DeviceCode);
public sealed record DeviceSession(string AccessToken, int ExpiresIn, string Email);

public sealed class DeviceCodeEndpoint(DeviceService devices, LocalRateLimiter limiter, ServerConfig config) : Endpoint<DeviceCodeRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/device/code");
        AllowAnonymous();
        Tags("Auth");
        Summary("Start CLI sign-in");
        Description("Returns a link that holds the whole code. A signed-in user approves it in the browser while the CLI polls. The link expires after 10 minutes.");
        Produces<DeviceCodes>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(DeviceCodeRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        return ValueTask.FromResult(Create(request));
    }

    private IResult Create(DeviceCodeRequest request)
    {
        var address = LocalRateLimiter.ClientKey(HttpContext.Connection.RemoteIpAddress);
        if (limiter.Acquire("device-start:" + address, 10) is RateLimitExceeded blocked)
        {
            return AuthHttp.Throttled(HttpContext, blocked.RetryAfter);
        }
        if (request.Client != "cli" || string.IsNullOrWhiteSpace(request.DeviceName) || !SignInClient.IsDeviceName(request.DeviceName))
        {
            return RequestAuth.ErrorResult(400, "invalid_request", $"Use the CLI with a device name of 1 to {SignInClient.MaxDeviceNameLength} characters.");
        }
        var origin = HttpContext.RequestServices.GetService<DashboardOptions>()?.PublicUri ?? new Uri(config.PublicUrl);
        var uri = new Uri(origin, "/activate").AbsoluteUri;
        return devices.Create(request.DeviceName.Trim(), SignInClient.FromBrowser(HttpContext).Country, uri) switch
        {
            DeviceCodes codes => Results.Json(codes, ServerJson.Options),
            DeviceCapacity => AuthHttp.Busy(HttpContext, TimeSpan.FromMinutes(1)),
        };
    }
}

public sealed class DeviceTokenEndpoint(DeviceService devices, LocalRateLimiter limiter) : Endpoint<DeviceTokenRequest, IResult>
{
    public override void Configure()
    {
        Post("/auth/device/token");
        AllowAnonymous();
        Tags("Auth");
        Summary("Finish CLI sign-in");
        Description("Poll every 3 seconds with the device code. Returns one session token after approval, or authorization_pending, slow_down, access_denied or expired_token.");
        Produces<DeviceSession>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(DeviceTokenRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var address = LocalRateLimiter.ClientKey(HttpContext.Connection.RemoteIpAddress);
        if (limiter.Acquire("device-poll:" + address, 120) is RateLimitExceeded)
        {
            return RequestAuth.ErrorResult(429, "slow_down", "Wait before checking again.");
        }
        if (request.DeviceCode is not { Length: 49 } code)
        {
            return RequestAuth.ErrorResult(400, "expired_token", "Start sign-in again.");
        }
        return await devices.PollAsync(code, cancellationToken) switch
        {
            DeviceSession session => Results.Json(session, ServerJson.Options),
            RestartDeviceLogin => RequestAuth.ErrorResult(400, "sign_in_failed", "Sign-in failed. Run ts login again."),
            DeviceUnavailable => AuthHttp.Busy(HttpContext, TimeSpan.FromSeconds(3)),
            PendingDevice => RequestAuth.ErrorResult(400, "authorization_pending", "Approve the request in your browser."),
            SlowPoll => RequestAuth.ErrorResult(400, "slow_down", "Wait before checking again."),
            DeniedDevice => RequestAuth.ErrorResult(400, "access_denied", "Sign-in was denied."),
            ExpiredDevice => RequestAuth.ErrorResult(400, "expired_token", "Start sign-in again."),
        };
    }
}

internal sealed class DevicePeerEndpoint(PeerAuth auth, DeviceService devices) : Endpoint<DeviceCall, IResult>
{
    public override void Configure()
    {
        Post(DeviceService.Path);
        AuthenticateInHandler();
        Metadata(new ExcludeFromDescriptionAttribute());
        Tags("Auth");
    }

    public override async ValueTask<IResult> HandleAsync(DeviceCall request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (auth.Verify(HttpContext) is not PeerAuthorized) { return Results.Unauthorized(); }
        return Results.Json(await devices.ServeAsync(request, cancellationToken), ServerJson.Options);
    }
}
