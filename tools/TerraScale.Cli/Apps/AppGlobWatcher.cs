using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace TerraScale.Cli.Apps;

internal sealed class AppGlobWatcher : IDisposable
{
    private static readonly string[] DefaultIgnoredDirs = [".git", ".terrascale-data", "node_modules", "target", ".cache"];
    private readonly string root;
    private readonly string rootPrefix;
    private readonly Regex[] patterns;
    private readonly bool ignoreBuildOutputs;
    private readonly FileSystemWatcher watcher;
    private readonly Channel<DateTimeOffset> changes = Channel.CreateBounded<DateTimeOffset>(new BoundedChannelOptions(16)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
    });

    internal AppGlobWatcher(string directory, IReadOnlyList<string> globs, string? componentPath, string? assetsDirectory, string? buildCommand)
    {
        root = Path.GetFullPath(directory);
        rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        ignoreBuildOutputs = !string.IsNullOrWhiteSpace(buildCommand);

        var allGlobs = new List<string>
        {
            AppProjectLoader.ManifestFileName,
            AppDevConfig.FileName,
        };

        if (globs.Count > 0)
        {
            allGlobs.AddRange(globs);
        }
        else if (ignoreBuildOutputs)
        {
            allGlobs.Add("**/*");
        }
        else if (!string.IsNullOrWhiteSpace(componentPath))
        {
            allGlobs.Add(NormalizeGlob(componentPath));
        }

        if (!string.IsNullOrWhiteSpace(assetsDirectory))
        {
            var normalized = NormalizeGlob(assetsDirectory).TrimEnd('/');
            allGlobs.Add($"{normalized}/**/*");
        }

        patterns = allGlobs.Distinct(StringComparer.Ordinal).Select(CompileGlob).ToArray();
        watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        watcher.Changed += OnEvent;
        watcher.Created += OnEvent;
        watcher.Deleted += OnEvent;
        watcher.Renamed += OnRenamed;
        watcher.EnableRaisingEvents = true;
    }

    internal async ValueTask<DateTimeOffset?> WaitForChangeAsync(TimeSpan debounce, CancellationToken ct)
    {
        if (!await changes.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var firstAt = TimeProvider.System.GetUtcNow();
        while (changes.Reader.TryRead(out var at))
        {
            firstAt = at;
        }

        using var timer = new PeriodicTimer(debounce, TimeProvider.System);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var gotMore = false;
            while (changes.Reader.TryRead(out _))
            {
                gotMore = true;
            }

            if (!gotMore)
            {
                break;
            }
        }

        return firstAt;
    }

    private void OnEvent(object sender, FileSystemEventArgs e) => Consider(e.FullPath);

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        Consider(e.OldFullPath);
        Consider(e.FullPath);
    }

    private void Consider(string fullPath)
    {
        if (!fullPath.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            return;
        }

        var relative = fullPath[rootPrefix.Length..].Replace('\\', '/');
        if (relative.Length == 0 || IsIgnored(relative))
        {
            return;
        }

        for (var i = 0; i < patterns.Length; i++)
        {
            if (patterns[i].IsMatch(relative))
            {
                changes.Writer.TryWrite(TimeProvider.System.GetUtcNow());
                return;
            }
        }
    }

    private bool IsIgnored(string relative)
    {
        var segments = relative.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (seg.Length == 0)
            {
                continue;
            }

            for (var j = 0; j < DefaultIgnoredDirs.Length; j++)
            {
                if (string.Equals(seg, DefaultIgnoredDirs[j], StringComparison.Ordinal))
                {
                    return true;
                }
            }

            if (ignoreBuildOutputs && i < segments.Length - 1 && (seg is "bin" or "obj" or "dist"))
            {
                if (patterns.Length > 2 && !ExplicitlyMentionsDir(seg))
                {
                    return true;
                }
            }
        }

        var fileName = segments[^1];
        return fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".swp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".swx", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith('~');
    }

    private bool ExplicitlyMentionsDir(string dir)
    {
        for (var i = 0; i < patterns.Length; i++)
        {
            var text = patterns[i].ToString();
            if (text.Contains(dir, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeGlob(string glob) =>
        glob.Replace('\\', '/').TrimStart('.', '/');

    internal static Regex CompileGlob(string rawGlob)
    {
        var glob = rawGlob.Replace('\\', '/');
        if (glob.StartsWith("./", StringComparison.Ordinal))
        {
            glob = glob[2..];
        }

        var sb = new StringBuilder(glob.Length * 2 + 4);
        sb.Append('^');
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else if (c == '{')
            {
                var close = glob.IndexOf('}', i + 1);
                if (close > i + 1)
                {
                    var parts = glob[(i + 1)..close].Split(',');
                    sb.Append("(?:");
                    for (var p = 0; p < parts.Length; p++)
                    {
                        if (p > 0)
                        {
                            sb.Append('|');
                        }

                        sb.Append(Regex.Escape(parts[p]));
                    }

                    sb.Append(')');
                    i = close;
                }
                else
                {
                    sb.Append(Regex.Escape("{"));
                }
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    public void Dispose()
    {
        watcher.EnableRaisingEvents = false;
        watcher.Changed -= OnEvent;
        watcher.Created -= OnEvent;
        watcher.Deleted -= OnEvent;
        watcher.Renamed -= OnRenamed;
        watcher.Dispose();
        changes.Writer.TryComplete();
    }
}
