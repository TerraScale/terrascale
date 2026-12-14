namespace TerraScale.Server.Infrastructure;

public readonly record struct PlatformLeaseUnavailable(string Detail);

public readonly union PlatformLeaseOutcome(FileStream, PlatformLeaseUnavailable);

public static class PlatformMigrationLease
{
    public static PlatformLeaseOutcome Acquire(string dataDirectory, bool exclusive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        try
        {
            Directory.CreateDirectory(dataDirectory);
            return new FileStream(
                Path.Combine(dataDirectory, "platform-layout.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                exclusive ? FileShare.None : FileShare.ReadWrite);
        }
        catch (IOException error)
        {
            return new PlatformLeaseUnavailable($"Cannot lock the platform layout. Stop the server and any other migration process before offline changes. {error.Message}");
        }
        catch (UnauthorizedAccessException error)
        {
            return new PlatformLeaseUnavailable(error.Message);
        }
    }
}
