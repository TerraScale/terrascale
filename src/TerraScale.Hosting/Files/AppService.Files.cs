namespace TerraScale.Hosting;

public sealed partial class AppService
{
    internal async ValueTask<HostingResult> ChangeFileAsync(
        AppFileScope scope, string version, string idOrName, byte[]? bytes, CancellationToken ct)
    {
        using var lease = await gates.AcquireAsync(scope.App.Id, ct);
        return await catalog.GetAsync(scope.App, ct) switch
        {
            AppRecord current when regions.Denied(current, true) is HostingError denied => denied,
            AppRecord current when version != current.Version => HostingError.Conflict(),
            AppRecord when bytes is null => await files.DeleteAsync(scope, idOrName, ct),
            AppRecord => await AddFileAsync(scope, Guid.NewGuid().ToString("N"), idOrName, bytes, ct),
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> AddFileAsync(
        AppFileScope scope, string id, string name, byte[] bytes, CancellationToken ct) =>
        await files.ListAsync(scope, ct) switch
        {
            AppFileList list when list.Items.Count >= AppFiles.MaxFiles =>
                new HostingError(409, "folder_full", "Delete a file to free space in this folder."),
            AppFileList => await quota.WriteAsync(scope.App, bytes.LongLength,
                token => files.UploadAsync(scope, id, name, bytes, token), ct),
            HostingError error => error,
        };
}
