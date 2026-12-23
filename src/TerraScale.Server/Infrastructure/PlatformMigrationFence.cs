using System.Text.Json;

namespace TerraScale.Server.Infrastructure;

public sealed record PlatformMigrationFenceRecord(string RunId, string Node, DateTimeOffset FencedAt, string Phase);

public readonly record struct PlatformFenceAbsent;

public readonly record struct PlatformFenceUnreadable(string Detail);

public readonly union PlatformFenceState(PlatformMigrationFenceRecord, PlatformFenceAbsent, PlatformFenceUnreadable);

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
            + $"finish, roll back or release it with {PlatformMigrationLayout.LastMigrationRevision} before starting.";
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
}
