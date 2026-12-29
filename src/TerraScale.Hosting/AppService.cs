namespace TerraScale.Hosting;

public sealed class AppService(AppReleaseStore releases, AppOrigins origins)
{
    private static readonly HostingError InvalidName = HostingError.Invalid(
        "Use 1–32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.");

    public async ValueTask<HostedListResult> ListAsync(string projectId, CancellationToken cancellationToken) =>
        await releases.ListAsync(projectId, cancellationToken).ConfigureAwait(false) switch
        {
            AppReleaseAppRecords records => new HostedAppList(records.Items.Select(Describe).ToArray()),
            HostingError error => error,
        };

    public async ValueTask<HostedAppResult> GetAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        return await releases.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            AppReleaseAppRecord record => Describe(record),
            HostingError error => error,
        };
    }

    public ValueTask<HostedAppResult> DeployAsync(AppKey key, DeployAppRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        _ = origins;
        return ValueTask.FromResult<HostedAppResult>(
            HostingError.Invalid("Component deployments have been replaced by WebAssembly module releases."));
    }

    private HostedAppInfo Describe(AppReleaseAppRecord record)
    {
        var items = new AppRelease[record.Releases.Count];
        for (var i = 0; i < record.Releases.Count; i++)
        {
            var release = record.Releases[i];
            var bytes = (int)Math.Clamp(release.ModuleBytes, 0, int.MaxValue);
            items[i] = new AppRelease(release.Version, release.CreatedAt, bytes);
        }

        return new HostedAppInfo(record.Key.ProjectId, record.Key.Name, origins.Url(record.Key), record.Version, record.UpdatedAt, items);
    }
}
