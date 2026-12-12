using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal sealed class LocalAppFiles(string root)
{
    private const int NameBytes = 100 * 3;

    internal AppFiles Bind() => new(ListAsync, ReadAsync, UploadAsync, DeleteAsync, PurgeAsync);

    private async ValueTask<AppFileListResult> ListAsync(AppFileScope scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Valid(scope))
        {
            return Invalid();
        }

        try
        {
            var folder = Folder(scope);
            if (!Safe(folder))
            {
                return HostingError.Storage();
            }
            if (!folder.Exists)
            {
                return new AppFileList([]);
            }

            var items = new List<AppFileEntry>();
            foreach (var file in folder.EnumerateFiles())
            {
                ct.ThrowIfCancellationRequested();
                if (!AppFiles.IsId(file.Name))
                {
                    continue;
                }
                if (!Safe(file) || items.Count >= AppFiles.MaxFiles)
                {
                    return HostingError.Storage();
                }

                await using var stream = file.OpenRead();
                if (await ReadEntryAsync(stream, file.Name, ct) is not { } entry)
                {
                    return HostingError.Storage();
                }
                items.Add(entry);
            }
            items.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
            return new AppFileList(items);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return HostingError.Storage();
        }
    }

    private async ValueTask<AppFileReadResult> ReadAsync(AppFileScope scope, string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Valid(scope) || !AppFiles.IsId(id))
        {
            return Invalid();
        }

        try
        {
            var folder = Folder(scope);
            var file = new FileInfo(Path.Combine(folder.FullName, id));
            if (!Safe(folder) || !Safe(file))
            {
                return HostingError.Storage();
            }
            if (!file.Exists)
            {
                return HostingError.Missing();
            }

            await using var stream = file.OpenRead();
            if (await ReadEntryAsync(stream, id, ct) is not { } entry)
            {
                return HostingError.Storage();
            }
            var bytes = new byte[entry.Bytes];
            await stream.ReadExactlyAsync(bytes, ct);
            return new AppFileBody(entry.Name, bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return HostingError.Storage();
        }
    }

    private async ValueTask<HostingResult> UploadAsync(AppFileScope scope, string id, string name, byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Valid(scope) || !AppFiles.IsId(id) || !AppFiles.IsName(name) || bytes is not { Length: > 0 and <= AppFiles.MaxBytes })
        {
            return Invalid();
        }

        try
        {
            var folder = Folder(scope);
            if (!Safe(folder))
            {
                return HostingError.Storage();
            }
            folder.Create();
            var path = Path.Combine(folder.FullName, id);
            var temp = path + ".tmp";
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            try
            {
                await using (stream)
                {
                    var header = new byte[NameBytes];
                    Encoding.UTF8.GetBytes(name, header);
                    await stream.WriteAsync(header, ct);
                    await stream.WriteAsync(bytes, ct);
                }
                ct.ThrowIfCancellationRequested();
                File.Move(temp, path);
                return new HostingSuccess();
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return HostingError.Storage();
        }
    }

    private ValueTask<HostingResult> DeleteAsync(AppFileScope scope, string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Valid(scope) || !AppFiles.IsId(id))
        {
            return new(Invalid());
        }

        try
        {
            var folder = Folder(scope);
            var file = new FileInfo(Path.Combine(folder.FullName, id));
            if (!Safe(folder) || !Safe(file))
            {
                return new(HostingError.Storage());
            }
            if (!file.Exists)
            {
                return new(HostingError.Missing());
            }
            file.Delete();
            return new(new HostingSuccess());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(HostingError.Storage());
        }
    }

    private ValueTask<HostingResult> PurgeAsync(AppKey app, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (app is null || !Identifiers.IsValidDocumentId(app.ProjectId) || !AppOrigins.IsValidName(app.Name))
        {
            return new(Invalid());
        }

        try
        {
            var directory = new DirectoryInfo(AppPath(app));
            if (!Safe(directory))
            {
                return new(HostingError.Storage());
            }
            if (directory.Exists)
            {
                directory.Delete(recursive: true);
            }
            return new(new HostingSuccess());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(HostingError.Storage());
        }
    }

    private static async ValueTask<AppFileEntry?> ReadEntryAsync(FileStream stream, string id, CancellationToken ct)
    {
        var bytes = stream.Length - NameBytes;
        if (bytes is <= 0 or > AppFiles.MaxBytes)
        {
            return null;
        }
        var header = new byte[NameBytes];
        await stream.ReadExactlyAsync(header, ct);
        var name = Encoding.UTF8.GetString(header).TrimEnd('\0');
        return AppFiles.IsName(name) ? new AppFileEntry(id, name, bytes) : null;
    }

    private string AppPath(AppKey app) =>
        Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(app.Id))));

    private DirectoryInfo Folder(AppFileScope scope) =>
        new(Path.Combine(AppPath(scope.App), $"{scope.UserId}_{scope.Folder}"));

    private static bool Safe(FileSystemInfo entry)
    {
        if (entry is DirectoryInfo { Parent: { } parent } && !Safe(parent))
        {
            return false;
        }
        var attributes = entry.Attributes;
        var expected = entry is DirectoryInfo ? FileAttributes.Directory : 0;
        return attributes == (FileAttributes)(-1)
            || (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == expected;
    }

    private static bool Valid(AppFileScope scope) =>
        scope?.App is not null && Identifiers.IsValidDocumentId(scope.App.ProjectId) && AppFiles.IsValid(scope);

    private static HostingError Invalid() => HostingError.Invalid("Invalid application file.");
}
