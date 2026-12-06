using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Legal;

public static class LegalPages
{
    public const string LastUpdated = "December 6, 2026";
    public const string SupportEmail = "support@terrascale.tech";
    public const string PrivacyEmail = "privacy@terrascale.tech";
    public const string SecurityEmail = "security@terrascale.tech";

    public static async ValueTask<IResult> RenderAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TPage>(HttpContext context, DashboardSession session, CancellationToken cancellationToken)
        where TPage : IComponent
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(session);
        var signedIn = await session.ResolveAsync(context, cancellationToken) switch
        {
            DashboardUser => true,
            DashboardAnonymous => false,
            DashboardUnavailable => false,
        };
        context.Response.Headers.CacheControl = "no-cache";
        return RazorResults.Page<TPage>(DashboardResponses.Parameters((nameof(LegalLayout.SignedIn), signedIn)));
    }
}

public sealed class TermsEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.Terms);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        LegalPages.RenderAsync<TermsPage>(HttpContext, session, cancellationToken);
}

public sealed class PrivacyEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.Privacy);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        LegalPages.RenderAsync<PrivacyPage>(HttpContext, session, cancellationToken);
}

public sealed class SecurityEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.Security);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        LegalPages.RenderAsync<SecurityPage>(HttpContext, session, cancellationToken);
}
