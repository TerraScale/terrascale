using System.Text.Json;

namespace TerraScale.Server.Infrastructure;

public sealed record PlatformMigrationFenceRecord(string RunId, string Node, DateTimeOffset FencedAt, string Phase);

public readonly record struct PlatformFenceAbsent;

public readonly record struct PlatformFenceUnreadable(string Detail);

public readonly union PlatformFenceState(PlatformMigrationFenceRecord, PlatformFenceAbsent, PlatformFenceUnreadable);

public readonly record struct PlatformFenceWritten(string Path);

public readonly record struct PlatformFenceRemoved(string Path);

public readonly union PlatformFenceWriteOutcome(PlatformFenceWritten, PlatformFenceUnreadable);

public readonly union PlatformFenceRemoveOutcome(PlatformFenceRemoved, PlatformFenceAbsent, PlatformFenceUnreadable);

public static class PlatformMigrationFence
{
    public const string FileName = "platform-migration.fence";

    public static string PathFor(string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        return Path.Combine(dataDirectory, FileName);
    }

    public static bool IsFenced(string dataDirectory) => File.Exists(PathFor(dataDirectory));

    public static string RefusalReason(PlatformMigrationFenceRecord fence)
    {
        ArgumentNullException.ThrowIfNull(fence);
        return $"Platform migration run '{fence.RunId}' holds the write fence ({fence.Phase}) since {fence.FencedAt:O}; "
            + "finish, roll back or release it with the platform migration tool before starting.";
    }

    public static PlatformFenceState Read(string dataDirectory)
    {
        var path = PathFor(dataDirectory);
        if (!File.Exists(path))
        {
            return new PlatformFenceAbsent();
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            return JsonSerializer.Deserialize<PlatformMigrationFenceRecord>(bytes, ServerJson.Options) switch
            {
                { RunId.Length: > 0 } fence => fence,
                { } => new PlatformFenceUnreadable($"The fence file '{path}' has no run id."),
                null => new PlatformFenceUnreadable($"The fence file '{path}' is empty."),
            };
        }
        catch (JsonException ex)
        {
            return new PlatformFenceUnreadable($"The fence file '{path}' is not valid: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new PlatformFenceUnreadable(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new PlatformFenceUnreadable(ex.Message);
        }
    }

    public static PlatformFenceWriteOutcome Write(string dataDirectory, PlatformMigrationFenceRecord fence)
    {
        ArgumentNullException.ThrowIfNull(fence);
        var path = PathFor(dataDirectory);
        return PlatformMigrationFiles.WriteDurable(path, JsonSerializer.SerializeToUtf8Bytes(fence, ServerJson.Options)) switch
        {
            null => new PlatformFenceWritten(path),
            { } failure => new PlatformFenceUnreadable(failure),
        };
    }

    public static PlatformFenceRemoveOutcome Remove(string dataDirectory)
    {
        var path = PathFor(dataDirectory);
        if (!File.Exists(path))
        {
            return new PlatformFenceAbsent();
        }

        try
        {
            File.Delete(path);
            return new PlatformFenceRemoved(path);
        }
        catch (IOException ex)
        {
            return new PlatformFenceUnreadable(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new PlatformFenceUnreadable(ex.Message);
        }
    }
}

public static class PlatformMigrationFiles
{
    public static string? WriteDurable(string path, ReadOnlySpan<byte> content)
    {
        ArgumentNullException.ThrowIfNull(path);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
            return null;
        }
        catch (IOException ex)
        {
            DeleteQuietly(temp);
            return ex.Message;
        }
        catch (UnauthorizedAccessException ex)
        {
            DeleteQuietly(temp);
            return ex.Message;
        }
    }

    public static string? CopyDurable(string source, string destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        var temp = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (Path.GetDirectoryName(destination) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }

            File.Move(temp, destination, overwrite: false);
            return null;
        }
        catch (IOException ex)
        {
            DeleteQuietly(temp);
            return ex.Message;
        }
        catch (UnauthorizedAccessException ex)
        {
            DeleteQuietly(temp);
            return ex.Message;
        }
    }

    public static string? Sha256(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
