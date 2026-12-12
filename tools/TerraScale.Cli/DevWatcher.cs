using System.IO.Enumeration;

namespace TerraScale.Cli;

internal static class DevWatcher
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "artifacts", "build", "cache", "dist", "node_modules", "out", "packages", "target",
    };

    private readonly record struct Source(string Path, long Length, DateTimeOffset LastWrite);

    internal static async Task WatchAsync(string directory, Func<CancellationToken, Task> rebuild, CancellationToken ct)
    {
        var root = Path.GetFullPath(directory);
        try
        {
            ct.ThrowIfCancellationRequested();
            var previous = Scan(root, ct);
            var pending = false;
            using var timer = new PeriodicTimer(Interval, TimeProvider.System);
            while (await timer.WaitForNextTickAsync(ct))
            {
                var current = Scan(root, ct);
                if (current is null)
                {
                    continue;
                }

                var changed = previous is not null && !current.SetEquals(previous);
                previous = current;
                if (pending && !changed)
                {
                    ct.ThrowIfCancellationRequested();
                    await rebuild(ct);
                }

                pending = changed;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static HashSet<Source>? Scan(string root, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint,
        };

        try
        {
            var files = new FileSystemEnumerable<Source>(root,
                static (ref FileSystemEntry entry) => new Source(entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc), options)
            {
                ShouldRecursePredicate = static (ref FileSystemEntry entry) =>
                    !entry.FileName.StartsWith('.') && !IgnoredDirectories.Contains(entry.FileName.ToString()),
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return !entry.IsDirectory && IsSource(entry.FileName);
                },
            };
            return files.ToHashSet();
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool IsSource(ReadOnlySpan<char> name)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return name.Equals("terrascale.json", comparison)
            || name.Equals("Cargo.toml", comparison)
            || name.EndsWith(".rs", comparison)
            || name.EndsWith(".csproj", comparison)
            || name.EndsWith(".wit", comparison)
            || (name.EndsWith(".props", comparison) && !name.EndsWith(".g.props", comparison))
            || (name.EndsWith(".targets", comparison) && !name.EndsWith(".g.targets", comparison))
            || (name.EndsWith(".cs", comparison)
                && !name.EndsWith(".g.cs", comparison)
                && !name.EndsWith(".g.i.cs", comparison)
                && !name.EndsWith(".generated.cs", comparison));
    }
}
