namespace TerraScale.Ui.Runtime;

public readonly record struct DashboardProducts(bool Apps, bool PlatformOwner, bool Functions = false)
{
    public bool Allows(string tab) => tab switch
    {
        "apps" => Apps,
        "functions" => Functions,
        DashboardTabs.AdminKey or DashboardTabs.ConsoleSignInKey => PlatformOwner,
        _ => true,
    };
}

public interface IDashboardProducts
{
    ValueTask<DashboardProducts> ResolveAsync(string userId, CancellationToken cancellationToken);
}
