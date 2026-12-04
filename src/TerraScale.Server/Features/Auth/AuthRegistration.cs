namespace TerraScale.Server.Features.Auth;

public static class AuthRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleAuthCleanup() => services;
    }
}
