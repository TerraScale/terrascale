namespace TerraScale.Dashboard.Runtime;

public static class EarlyCredentialMemory
{
    private const string None = "none";
    private const string Some = "some";

    public static async Task<EarlyCredentials> FindAsync(
        HttpContext context,
        TerraScaleClient client,
        DashboardUser user,
        IReadOnlyList<ProjectInfo> projects,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(projects);
        if (projects.Count == 0)
        {
            return EarlyCredentials.None;
        }

        var remembered = DashboardCookies.Read(context, DashboardCookies.EarlyCredentials);
        if (string.Equals(remembered, Answer(user, None), StringComparison.Ordinal))
        {
            return EarlyCredentials.None;
        }

        if (string.Equals(remembered, Answer(user, Some), StringComparison.Ordinal))
        {
            return EarlyCredentials.Some;
        }

        var found = await EarlyCredentialLookup.FindAsync(client, projects, cancellationToken);
        if (found != EarlyCredentials.Unknown)
        {
            DashboardCookies.SetEarlyCredentials(context, Answer(user, found == EarlyCredentials.Some ? Some : None));
        }

        return found;
    }

    private static string Answer(DashboardUser user, string answer) => $"{user.Id}.{answer}";
}
