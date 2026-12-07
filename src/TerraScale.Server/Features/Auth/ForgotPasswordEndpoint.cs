using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class ForgotPasswordEndpoint(
    AuthStore authStore,
    AuthEmailService emails,
    LocalRateLimiter limiter,
    TimeProvider timeProvider,
    ILogger<ForgotPasswordEndpoint> logger) : Endpoint<ForgotPasswordRequest, IResult>
{
    public const int PerEmailLimitPerMinute = 1;
    public const int PerEmailWindowLimit = 3;
    public static readonly TimeSpan PerEmailWindow = TimeSpan.FromMinutes(15);
    public const string AcceptedMessage = "If an account exists for that email, a password reset link has been sent.";

    private const int MaxTrackedEmails = 50_000;
    private static readonly Lock WindowGate = new();
    private static readonly Dictionary<string, Queue<DateTimeOffset>> WindowHits = new(StringComparer.Ordinal);

    public override void Configure()
    {
        Post("/auth/forgot-password");
        AllowAnonymous();
        Tags("Auth");
        Summary("Request password reset");
        Description("Emails a single-use password reset link that expires after 1 hour to the account with this address. Prior unused links stay valid until redeemed or expired so repeated requests cannot lock out recovery; redeeming any link revokes all remaining links and sessions. Always returns 202 with the same body whether or not an account exists, so the response never reveals which addresses are registered. Rate limited per client and per email address.");
        Produces<ForgotPasswordResponse>(StatusCodes.Status202Accepted);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        if (AccountRules.NormalizeEmail(request.Email) is { } email
            && emails.IsEnabled
            && limiter.Acquire($"forgot-email:{email}", PerEmailLimitPerMinute) is RateLimitAllowed
            && TryAcquireEmailWindow(email, timeProvider.GetUtcNow()))
        {
            await SendIfRegisteredAsync(email, cancellationToken);
        }

        return Results.Json(new ForgotPasswordResponse(true, AcceptedMessage), ServerJson.Options, statusCode: StatusCodes.Status202Accepted);
    }

    private async ValueTask SendIfRegisteredAsync(string email, CancellationToken cancellationToken)
    {
        var lookup = await authStore.FindUserByEmailAsync(email, cancellationToken);
        switch (lookup)
        {
            case UserInfo user:
                Report(await emails.SendPasswordResetAsync(user, cancellationToken));
                break;
            case UserNotFound:
                break;
            case SystemStorageError failure:
                LogResetFailed(logger, failure.Message);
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
                LogResetFailed(logger, unavailable.Reason);
                break;
            case SystemStorageError failure:
                LogResetFailed(logger, failure.Message);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Password reset email was not queued: {Reason}")]
    private static partial void LogResetFailed(ILogger logger, string reason);
}
