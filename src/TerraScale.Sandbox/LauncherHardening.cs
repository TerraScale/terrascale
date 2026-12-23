namespace TerraScale.Sandbox;

public static class LauncherHardening
{
    public static string? Apply()
    {
        if (!OperatingSystem.IsLinux())
        {
            return "sandbox: Linux is required";
        }

        var nonDumpable = Native.Prctl(Native.PrSetDumpable, 0, 0, 0, 0) == 0;
        var noNewPrivileges = Native.Prctl(Native.PrSetNoNewPrivs, 1, 0, 0, 0) == 0;
        return (nonDumpable, noNewPrivileges) switch
        {
            (false, _) => "prctl: dumpable flag could not be cleared",
            (_, false) => "prctl: no_new_privs failed",
            (true, true) => null,
        };
    }
}
