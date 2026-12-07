using TerraScale.Endpoints;
using TerraScale.Landing.Pages.Landing.ViewModels;

namespace TerraScale.Landing;

public static class LandingRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleLanding()
        {
            services.AddSingleton<LandingHealthCache>();
            services.AddSingleton<LandingViewModel>();
            GeneratedEndpoints.AddTerraScaleEndpoints(services);
            return services;
        }
    }
}
