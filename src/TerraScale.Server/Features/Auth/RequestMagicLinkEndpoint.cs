using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public sealed partial class RequestMagicLinkEndpoint(
    AuthPageStore pages,
    AuthStore authStore,
    AuthEmailService emails,
    LocalRateLimiter limiter,
    TimeProvider timeProvider,
    ILogger<RequestMagicLinkEndpoint> logger) : Endpoint<MagicLinkRequest, IResult>
{
    public const int PerEmailLimitPerMinute = 1;
    public const int PerEmailWindowLimit = 5;
    public static readonly TimeSpan PerEmailWindow = TimeSpan.FromHours(1);
    public const string AcceptedMessage = "If an account exists for that email, a sign-in link has been sent.";

    private const int MaxTrackedEmails = 50_000;
    private static readonly Lock WindowGate = new();
    private static readonly Dictionary<string, Queue<DateTimeOffset>> WindowHits = new(StringComparer.Ordinal);

    public override void Configure()
    {
        Post("/auth/login/magic");
        AllowAnonymous();
        Tags("Auth");
        Summary("Request magic sign-in link");
        Description("Emails a single-use magic sign-in link that expires after 10 minutes to the account with this address. Any prior unused link for the account is replaced. Always returns 202 with the same body whether or not an account exists, so the response never reveals which addresses are registered. Rate limited per client and per email address.");
        Produces<MagicLinkRequestedResponse>(StatusCodes.Status202Accepted);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(MagicLinkRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (await pages.PlatformMethodBlockedAsync(AuthMethods.MagicLinkKey, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        if (AccountRules.NormalizeEmail(request.Email) is { } email
            && emails.IsEnabled
            && limiter.Acquire($"magic-link:{email}", PerEmailLimitPerMinute) is RateLimitAllowed
            && TryAcquireEmailWindow(email, timeProvider.GetUtcNow()))
        {
            await SendIfRegisteredAsync(email, cancellationToken);
        }

        return Results.Json(new MagicLinkRequestedResponse(true, AcceptedMessage), ServerJson.Options, statusCode: StatusCodes.Status202Accepted);
    }

    private async ValueTask SendIfRegisteredAsync(string email, CancellationToken cancellationToken)
    {
        var lookup = await authStore.FindUserByEmailAsync(email, cancellationToken);
        switch (lookup)
        {
            case UserInfo user:
                Guid? flow = HttpContext.RequestServices.GetService<DashboardOptions>() is { } dashboard
                    && dashboard.IsConsoleInternal(HttpContext)
                    && Guid.TryParseExact(HttpContext.Request.Headers[DashboardSdkFactory.MagicLinkFlowHeader].ToString(), "N", out var id)
                        ? id
                        : null;
                Report(await emails.SendMagicLinkAsync(user, flow, cancellationToken));
                break;
            case UserNotFound:
                break;
            case SystemStorageError failure:
                LogSendFailed(logger, failure.Message);
                break;
        }
    }

    private void Report(AuthEmailOutcome outcome)
    {
        switch (outcome)
        {
            case AuthEmailQueued:
                break;
            case AuthEmailUnavailable unavailable:
                LogSendFailed(logger, unavailable.Reason);
                break;
            case SystemStorageError failure:
                LogSendFailed(logger, failure.Message);
                break;
        }
    }

    private static bool TryAcquireEmailWindow(string email, DateTimeOffset now)
    {
        var cutoff = now - PerEmailWindow;
        lock (WindowGate)
        {
            if (WindowHits.Count >= MaxTrackedEmails && !WindowHits.ContainsKey(email))
            {
                SweepWindowLocked(cutoff);
                if (WindowHits.Count >= MaxTrackedEmails)
                {
                    return false;
                }
            }

            if (!WindowHits.TryGetValue(email, out var timestamps))
            {
                timestamps = new Queue<DateTimeOffset>(PerEmailWindowLimit);
                WindowHits[email] = timestamps;
            }

            while (timestamps.Count > 0 && timestamps.Peek() <= cutoff)
            {
                timestamps.Dequeue();
            }

            if (timestamps.Count >= PerEmailWindowLimit)
            {
                return false;
            }

            timestamps.Enqueue(now);
            return true;
        }
    }

    private static void SweepWindowLocked(DateTimeOffset cutoff)
    {
        List<string>? stale = null;
        foreach (var (key, queue) in WindowHits)
        {
            while (queue.Count > 0 && queue.Peek() <= cutoff)
            {
                queue.Dequeue();
            }

            if (queue.Count == 0)
            {
                stale ??= [];
                stale.Add(key);
            }
        }

        if (stale is not null)
        {
            foreach (var key in stale)
            {
                WindowHits.Remove(key);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Magic sign-in link was not queued: {Reason}")]
    private static partial void LogSendFailed(ILogger logger, string reason);
}
