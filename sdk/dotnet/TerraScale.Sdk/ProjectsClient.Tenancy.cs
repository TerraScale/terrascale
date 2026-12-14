namespace TerraScale.Sdk;

public sealed partial class ProjectsClient
{
    public TenancyClient Tenancy(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        return new TenancyClient(_transport, projectId);
    }
}
