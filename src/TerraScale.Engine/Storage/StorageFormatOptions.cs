namespace TerraScale.Engine.Storage;

public static class StorageFormatOptions
{
    public const string CompactStorageVariable = "TS_COMPACT_STORAGE";

    public static bool ResolveCompactStorage(bool hasPeers = false)
    {
        _ = hasPeers;
        var raw = Environment.GetEnvironmentVariable(CompactStorageVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        return raw.Trim() is not ("0" or "false" or "FALSE" or "False" or "no" or "off");
    }
}
