using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Cli;

internal static class AppSources
{
    internal readonly record struct Entry(string Path, long Length, DateTimeOffset LastWrite);

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules",
    };

    private static readonly string[] BuildConfiguration =
    [
        "Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "Directory.Packages.props",
        "NuGet.config", "global.json", ".editorconfig", ".globalconfig",
    ];

    private static readonly byte[] NullSeparator = [0];

    internal static HashSet<Entry>? Scan(string root, CancellationToken ct)
    {
        try
        {
            var entries = Enumerate(Path.GetFullPath(root), ct).ToHashSet();
            foreach (var file in AncestorConfiguration(root))
            {
                entries.Add(new Entry(file.FullName, file.Length, file.LastWriteTimeUtc));
            }

            return entries;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static async Task<string> FingerprintAsync(string root, CancellationToken ct)
    {
        root = Path.GetFullPath(root);
        var files = Enumerate(root, ct)
            .Select(entry => (Name: Path.GetRelativePath(root, entry.Path).Replace('\\', '/'), entry.Path))
            .Concat(AncestorConfiguration(root).Select(file => (Name: "^" + file.FullName.Replace('\\', '/'), Path: file.FullName)))
            .OrderBy(file => file.Name, StringComparer.Ordinal)
            .ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[SHA256.HashSizeInBytes];
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(file.Name));
            hash.AppendData(NullSeparator);
            await using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
            await SHA256.HashDataAsync(stream, buffer, ct);
            hash.AppendData(buffer);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static FileSystemEnumerable<Entry> Enumerate(string root, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        return new FileSystemEnumerable<Entry>(root,
            static (ref FileSystemEntry entry) => new Entry(entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc), options)
        {
            ShouldRecursePredicate = static (ref FileSystemEntry entry) =>
                !entry.FileName.StartsWith('.') && !IgnoredDirectories.Contains(entry.FileName.ToString()),
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                ct.ThrowIfCancellationRequested();
                return !entry.IsDirectory && IsSource(entry.FileName);
            },
        };
    }

    private static IEnumerable<FileInfo> AncestorConfiguration(string root)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(root)).Parent; directory is not null; directory = directory.Parent)
        {
            foreach (var name in BuildConfiguration)
            {
                FileInfo file;
                try
                {
                    file = new FileInfo(Path.Combine(directory.FullName, name));
                    if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                yield return file;
            }
        }
    }

    private static bool IsSource(ReadOnlySpan<char> name)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (name.StartsWith('.'))
        {
            return name.Equals(".editorconfig", comparison) || name.Equals(".globalconfig", comparison);
        }

        return !name.EndsWith("~", comparison)
            && !name.EndsWith(".swp", comparison)
            && !name.EndsWith(".swx", comparison)
            && !name.EndsWith(".tmp", comparison)
            && !name.EndsWith("___jb_tmp___", comparison)
            && !name.EndsWith("___jb_old___", comparison)
            && !name.Equals("4913", comparison);
    }
}
