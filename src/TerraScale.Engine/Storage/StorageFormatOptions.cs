namespace TerraScale.Engine.Storage;

public static class StorageFormatOptions
{
    public const string CompactStorageVariable = "TS_COMPACT_STORAGE";

    public static bool ResolveCompactStorage(bool hasPeers)
    {
        var raw = Environment.GetEnvironmentVariable(CompactStorageVariable);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            return raw.Trim() switch
            {
                "1" or "true" or "TRUE" or "True" or "yes" or "on" => true,
                "0" or "false" or "FALSE" or "False" or "no" or "off" => false,
                _ => !hasPeers,
            };
        }

        return !hasPeers;
    }
}
