namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public static class SchemaApplyGate
{
    private static readonly Lock Gate = new();
    private static readonly HashSet<string> Running = new(StringComparer.Ordinal);

    public static string Key(string projectId, string database, string collection) => $"{projectId}/{database}/{collection}";

    public static bool TryEnter(string key)
    {
        lock (Gate)
        {
            return Running.Add(key);
        }
    }

    public static void Exit(string key)
    {
        lock (Gate)
        {
            Running.Remove(key);
        }
    }
}
