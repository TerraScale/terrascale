using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class BrowserAssets
{
    internal static string Folder(string root) => Path.Combine(Path.GetFullPath(root), "dist", "browser");

    public static AppBytesResult Attach(string root, AppBytesResult built) => built switch
    {
        byte[] component => Attach(root, component),
        HostingError error => error,
    };

    private static AppBytesResult Attach(string root, byte[] component)
    {
        var folder = new DirectoryInfo(Folder(root));
        try
        {
            if (!folder.Exists)
            {
                return component;
            }
            if (folder.LinkTarget is not null || folder.Parent?.LinkTarget is not null)
            {
                return HostingError.Invalid("dist/browser must be a real folder inside the app, not a link.");
            }

            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            long total = 0;
            var pending = new Stack<(DirectoryInfo Directory, string Prefix, int Depth)>();
            pending.Push((folder, "", 0));
            while (pending.TryPop(out var current))
            {
                foreach (var entry in current.Directory.EnumerateFileSystemInfos())
                {
                    if (entry.Name.StartsWith('.') || entry.Attributes.HasFlag(FileAttributes.Hidden) || entry.LinkTarget is not null)
                    {
                        continue;
                    }

                    var path = current.Prefix + entry.Name;
                    if (entry is DirectoryInfo directory)
                    {
                        if (current.Depth + 1 < AppAssets.MaxDepth)
                        {
                            pending.Push((directory, path + "/", current.Depth + 1));
                        }
                        continue;
                    }
                    if (entry is not FileInfo file || AppAssets.MediaType(path) is null)
                    {
                        continue;
                    }
                    if (!AppAssets.IsValidPath(path))
                    {
                        return HostingError.Invalid($"Rename or remove dist/browser/{path}. Browser assets use letters, digits, dots, hyphens and underscores, and never carry settings or secrets.");
                    }

                    total += file.Length;
                    if (files.Count >= AppAssets.MaxAssets || total > HostingLimits.MaxComponentBytes)
                    {
                        return HostingError.Invalid($"dist/browser must hold at most {AppAssets.MaxAssets} files and {HostingLimits.MaxComponentBytes} bytes.");
                    }
                    files[path] = File.ReadAllBytes(file.FullName);
                }
            }

            return files.Count == 0 ? component : AppAssets.Embed(component, files);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return HostingError.Invalid($"Could not read dist/browser. {error.Message}");
        }
    }
}
