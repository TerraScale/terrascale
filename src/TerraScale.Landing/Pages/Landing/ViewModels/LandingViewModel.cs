using TerraScale.Landing.Pages.Landing.Models;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Landing.ViewModels;

public sealed class LandingViewModel(
    DashboardSdkFactory sdk,
    DashboardSession session,
    DashboardOptions options,
    LandingHealthCache healthCache)
{
    public const string HealthPollRoute = "/_/landing/health";
    public const string HealthTargetId = "landing-health";

    public static readonly TimeSpan HealthPollInterval = TimeSpan.FromSeconds(30);

    public static readonly IReadOnlyList<LandingFeature> Features =
    [
        new("Database", "Schema-full collections", "Typed fields, required and unique constraints, allowed values, ranges and indexes validated on every write."),
        new("Layers", "Relations", "Ref fields with cascade, restrict or set-null deletes, plus relation includes in a single query."),
        new("Braces", "Schemaless documents", "Store any JSON when you are still discovering the shape, then promote fields to a hybrid schema."),
        new("FolderOpen", "Files", "Buckets and objects with SHA-256 integrity, served from the same project and quota."),
        new("KeyRound", "Auth & OAuth", "Email, Google and GitHub sign-in, scoped project API keys, and Sign in with TerraScale for third-party apps."),
        new("LineChart", "Live queries & analytics", "Live queries with optimistic writes, change streams over SSE, webhooks and per-project request analytics."),
    ];

    public async ValueTask<LandingPageModel> LoadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var client = sdk.Anonymous(context);
        var healthTask = healthCache.GetAsync(context, cancellationToken).AsTask();
        var plansTask = client.Billing.ListPlansAsync(cancellationToken);
        var signedIn = await session.ResolveAsync(context, cancellationToken) switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        var health = await healthTask;
        var (plans, plansError) = PlansOf(await plansTask);
        return new LandingPageModel(options.PublicUri, signedIn, health, plans, plansError);
    }

    private static (IReadOnlyList<BillingPlan> Plans, DashboardError? Error) PlansOf(ListBillingPlansOutcome outcome) => outcome switch
    {
        IReadOnlyList<BillingPlan> listed => (listed, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };
}
