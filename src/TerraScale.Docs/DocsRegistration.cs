using TerraScale.Endpoints;

namespace TerraScale.Docs;

public static class DocsRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleDocs()
        {
            GeneratedEndpoints.AddTerraScaleEndpoints(services);
            return services;
        }
    }
}
