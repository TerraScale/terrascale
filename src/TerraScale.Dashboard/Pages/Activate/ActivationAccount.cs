namespace TerraScale.Dashboard.Pages.Activate;

public static class ActivationAccount
{
    public static bool IsVerified(DashboardUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.Info.EmailVerified;
    }
}
