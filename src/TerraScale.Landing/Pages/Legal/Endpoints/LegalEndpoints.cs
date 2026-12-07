using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;
using TerraScale.Landing.Pages.Legal.Views;
using TerraScale.Ui.Runtime;

namespace TerraScale.Landing.Pages.Legal.Endpoints;

internal static class LegalRenderer
{
    public static async ValueTask<IResult> RenderAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TPage>(
        HttpContext context,
        DashboardSession session,
        CancellationToken cancellationToken)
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
        Tags("Landing");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        LegalRenderer.RenderAsync<TermsPage>(HttpContext, session, cancellationToken);
}

public sealed class PrivacyEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.Privacy);
        AllowAnonymous();
        Tags("Landing");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        LegalRenderer.RenderAsync<PrivacyPage>(HttpContext, session, cancellationToken);
}

public sealed class SecurityEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.Security);
        AllowAnonymous();
        Tags("Landing");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        LegalRenderer.RenderAsync<SecurityPage>(HttpContext, session, cancellationToken);
}
