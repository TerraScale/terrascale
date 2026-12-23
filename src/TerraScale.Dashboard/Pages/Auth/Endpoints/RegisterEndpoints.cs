using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class RegisterEndpoint(DashboardSession session, DashboardOptions options) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.Register);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var next = AuthRequest.NextFrom(HttpContext);
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser => Results.Redirect(next),
            DashboardAnonymous => AuthRenderer.Register(new RegisterPageModel(options, next)),
            DashboardUnavailable unavailable => AuthRenderer.Register(new RegisterPageModel(
                options,
                next,
                Error: DashboardErrorMapper.Map(unavailable.Failure) with { StatusCode = StatusCodes.Status200OK })),
        };
    }
}

public sealed class RegisterSubmitEndpoint(DashboardSdkFactory sdk, DashboardOptions options) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.Register);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var next = AuthRequest.NextFrom(HttpContext, form);
        var name = form["name"];
        var email = form["email"];
        var password = form.Raw("password");
        var outcome = await AuthViewModel.RegisterAsync(sdk.Anonymous(HttpContext), name, email, password, next, cancellationToken);
        return outcome switch
        {
            AuthSignedIn registered => Complete(registered),
            AuthFieldsWrong wrong => AuthRenderer.Register(new RegisterPageModel(options, next, name, email, Fields: wrong.Fields)),
            AuthFailed failed => AuthRenderer.Register(new RegisterPageModel(options, next, name, email, failed.Error)),
        };
    }

    private IResult Complete(AuthSignedIn registered)
    {
        DashboardSession.SignIn(HttpContext, registered.Token);
        return AuthRenderer.SeeOther(registered.Next);
    }
}
