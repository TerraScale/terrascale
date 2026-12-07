using TerraScale.Docs.Pages.ViewModels;
using TerraScale.Endpoints;

namespace TerraScale.Docs;

public static class DocsRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleDocs()
        {
            GeneratedEndpoints.AddTerraScaleEndpoints(services);
            services.AddSingleton<DocsIndex>();
            return services;
        }
    }
}
