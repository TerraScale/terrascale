namespace TerraScale.Functions.Hosting;

public sealed class FunctionsKillSwitch(string dataDirectory)
{
    public const string Variable = "TS_FUNCTIONS_KILL_SWITCH";
    public const string FileVariable = "TS_FUNCTIONS_KILL_SWITCH_FILE";
    public const string DefaultFileName = ".functions-disabled";

    private readonly bool envDisabled = IsOn(Environment.GetEnvironmentVariable(Variable));
    private readonly string filePath = Environment.GetEnvironmentVariable(FileVariable)?.Trim() is { Length: > 0 } configured
        ? Path.GetFullPath(configured)
        : Path.Combine(dataDirectory, DefaultFileName);
    private long checkedAt;
    private int fileDisabled;

    public string FilePath => filePath;

    public bool IsActive()
    {
        if (envDisabled)
        {
            return true;
        }

        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref checkedAt) >= 500)
        {
            var exists = File.Exists(filePath);
            Volatile.Write(ref fileDisabled, exists ? 1 : 0);
            Interlocked.Exchange(ref checkedAt, now);
            return exists;
        }

        return Volatile.Read(ref fileDisabled) != 0;
    }

    public static bool IsOn(string? value) =>
        value?.Trim().ToLowerInvariant() is "1" or "true" or "on";
}
