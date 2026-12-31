using TerraScale.Endpoints;

namespace TerraScale.Landing.Pages.Landing.Endpoints;

public sealed class ShellInstallEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/install");
        AllowAnonymous();
        Tags("Landing");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(Results.Stream(typeof(ShellInstallEndpoint).Assembly.GetManifestResourceStream("install.sh")!, "text/plain; charset=utf-8"));
}

public sealed class PowerShellInstallEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/install.ps1");
        AllowAnonymous();
        Tags("Landing");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(Results.Stream(typeof(PowerShellInstallEndpoint).Assembly.GetManifestResourceStream("install.ps1")!, "text/plain; charset=utf-8"));
}
