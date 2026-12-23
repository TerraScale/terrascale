namespace TerraScale.Ui.Runtime;

public sealed record DashboardUser(UserInfo Info, string Token)
{
    public DashboardProducts Products { get; init; }

    public string Id => Info.Id;

    public string Email => Info.Email;

    public string DisplayName => Info.Name.Trim().Length > 0 ? Info.Name.Trim() : Info.Email;

    public string Initials
    {
        get
        {
            var source = DisplayName.Trim();
            if (source.Length == 0)
            {
                return "?";
            }

            var parts = source.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var initials = parts.Length > 1 ? string.Concat(parts[0][..1], parts[^1][..1]) : source[..1];
            return initials.ToUpperInvariant();
        }
    }
}

public readonly record struct DashboardAnonymous(bool SessionEnded);

public readonly record struct DashboardUnavailable(ApiFailure Failure);

public readonly union DashboardSessionOutcome(DashboardUser, DashboardAnonymous, DashboardUnavailable);

public sealed class DashboardSession(DashboardSdkFactory sdk, IDashboardProducts products)
{
    private static readonly object OutcomeKey = new();

    public async ValueTask<DashboardSessionOutcome> ResolveAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Items.TryGetValue(OutcomeKey, out var cached) && cached is DashboardSessionOutcome known)
        {
            return known;
        }

        var outcome = await LoadAsync(context, cancellationToken);
        context.Items[OutcomeKey] = outcome;
        return outcome;
    }

    public static void SignIn(HttpContext context, string token)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(token);
        DashboardCookies.SetSession(context, token);
    }

    public static void SignOut(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        DashboardCookies.ClearSession(context);
        DashboardCookies.ClearProject(context);
        DashboardCookies.ClearEarlyCredentials(context);
    }

    private async ValueTask<DashboardSessionOutcome> LoadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (DashboardSdkFactory.SessionToken(context) is not { } token)
        {
            return new DashboardAnonymous(SessionEnded: false);
        }

        var client = sdk.ForToken(context, token);
        var outcome = await client.Auth.GetCurrentUserAsync(cancellationToken);
        return outcome switch
        {
            UserInfo user => new DashboardUser(user, token)
            {
                Products = context.Request.Path.StartsWithSegments("/app")
                    ? await products.ResolveAsync(user.Id, cancellationToken)
                    : default,
            },
            ApiFailure failure => FromFailure(context, failure),
        };
    }

    private static DashboardSessionOutcome FromFailure(HttpContext context, ApiFailure failure) => failure switch
    {
        Unauthorized => Expire(context),
        Forbidden => Expire(context),
        ValidationFailed => new DashboardUnavailable(failure),
        PlanLimitExceeded => new DashboardUnavailable(failure),
        NotFound => new DashboardUnavailable(failure),
        Conflict => new DashboardUnavailable(failure),
        PayloadTooLarge => new DashboardUnavailable(failure),
        RateLimited => new DashboardUnavailable(failure),
        ServiceUnavailable => new DashboardUnavailable(failure),
        ServerFailure => new DashboardUnavailable(failure),
        UnexpectedResponse => new DashboardUnavailable(failure),
        TransportFailure => new DashboardUnavailable(failure),
        RequestTimedOut => new DashboardUnavailable(failure),
    };

    private static DashboardAnonymous Expire(HttpContext context)
    {
        if (!context.Response.HasStarted)
        {
            SignOut(context);
        }

        return new DashboardAnonymous(SessionEnded: true);
    }
}
