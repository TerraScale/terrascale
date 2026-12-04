namespace TerraScale.Server.Features.Billing;

public static class BillingRegistration
{
    extension(WebApplication app)
    {
        public WebApplication UseTerraScaleRequestQuota() => app;
    }
}
