using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Functions.Runner;

namespace TerraScale.Functions.Hosting;

public sealed record SocketFolderReady(string Folder, string SocketPath);

public sealed record SocketFolderRefused(string Problem);

public readonly union SocketFolderOutcome(SocketFolderReady, SocketFolderRefused);

public static class SocketFolder
{
    public const string SocketName = "launcher.sock";

    private const int MaxSocketPathBytes = 100;

    private const int PrivatePermissions = 0x1C0;

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static SocketFolderOutcome Prepare(string dataDirectory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new SocketFolderRefused("functions need Linux");
        }

        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        var owner = SocketOwner.EffectiveUid();
        var problems = new List<string>();
        foreach (var candidate in Candidates(data, owner))
        {
            if (Inside(candidate, data))
            {
                problems.Add($"{candidate} is inside the data folder");
                continue;
            }

            var socket = Path.Combine(candidate, SocketName);
            if (Encoding.UTF8.GetByteCount(socket) > MaxSocketPathBytes)
            {
                problems.Add($"{socket} is longer than {MaxSocketPathBytes} bytes");
                continue;
            }

            if (Create(candidate, owner) is { } problem)
            {
                problems.Add(problem);
                continue;
            }

            return new SocketFolderReady(candidate, socket);
        }

        return new SocketFolderRefused("no private folder for the functions socket could be made: " + string.Join("; ", problems));
    }

    private static IEnumerable<string> Candidates(string data, int owner)
    {
        if (Path.GetDirectoryName(data) is { Length: > 0 } parent && Path.GetFileName(data) is { Length: > 0 } name)
        {
            yield return Path.Combine(parent, "." + name + ".functions");
        }

        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)), 0, 10);
        yield return Path.Combine(Path.GetTempPath(), $"ts-fn-{owner.ToString(CultureInfo.InvariantCulture)}-{suffix}");
    }

    private static bool Inside(string candidate, string data) =>
        string.Equals(candidate, data, StringComparison.Ordinal)
        || candidate.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static string? Create(string folder, int owner)
    {
        try
        {
            _ = Directory.CreateDirectory(folder, Private);
            if (SocketOwner.Inspect(folder) is not { } made)
            {
                return $"{folder} could not be checked";
            }

            if (!made.Directory || made.Uid != owner)
            {
                return made.Directory ? $"{folder} is owned by uid {made.Uid}, not by this server's uid {owner}" : $"{folder} is not a folder";
            }

            File.SetUnixFileMode(folder, Private);
            return SocketOwner.Inspect(folder) is { Permissions: PrivatePermissions } ? null : $"{folder} could not be limited to its owner";
        }
        catch (UnauthorizedAccessException error)
        {
            return $"{folder} could not be made: {error.Message}";
        }
        catch (IOException error)
        {
            return $"{folder} could not be made: {error.Message}";
        }
    }
}
