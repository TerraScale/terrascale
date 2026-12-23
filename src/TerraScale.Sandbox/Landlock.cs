using System.Runtime.InteropServices;

namespace TerraScale.Sandbox;

public static class Landlock
{
    private const long CreateRuleset = 444;
    private const long AddRule = 445;
    private const long RestrictSelf = 446;
    private const int CreateRulesetVersion = 1;
    private const int RulePathBeneath = 1;
    private const int RestrictThreadSync = 1 << 3;
    private const ulong Execute = 1UL << 0;
    private const ulong ReadFile = 1UL << 2;
    private const ulong ReadDirectory = 1UL << 3;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PathBeneath
    {
        public ulong AllowedAccess;
        public int ParentFd;
    }

    public static int Version()
    {
        var version = Native.Syscall(CreateRuleset, 0, 0, CreateRulesetVersion, 0);
        return version < 0 ? 0 : (int)version;
    }

    public static string? Restrict(int abi, IReadOnlyList<string> readOnlyRoots, string? writableDirectory)
    {
        var handledFs = (1UL << 16) - 1;

        var attr = new ulong[] { handledFs, 0b11, 0b11 };
        var attrHandle = GCHandle.Alloc(attr, GCHandleType.Pinned);
        long ruleset;
        try
        {
            ruleset = Native.Syscall(CreateRuleset, attrHandle.AddrOfPinnedObject(), attr.Length * sizeof(ulong), 0, 0);
        }
        finally
        {
            attrHandle.Free();
        }

        if (ruleset < 0)
        {
            return $"landlock: create ruleset failed (errno {Marshal.GetLastPInvokeError()})";
        }

        try
        {
            foreach (var root in readOnlyRoots)
            {
                var problem = Allow((int)ruleset, root, Execute | ReadFile | ReadDirectory, false);
                if (problem is not null)
                {
                    return problem;
                }
            }

            if (writableDirectory is not null)
            {
                var problem = Allow((int)ruleset, writableDirectory, handledFs & ~Execute, true);
                if (problem is not null)
                {
                    return problem;
                }
            }

            var restricted = Native.Syscall(RestrictSelf, (nint)ruleset, RestrictThreadSync, 0, 0);
            return restricted == 0 ? null : $"landlock: restrict with thread sync failed (errno {Marshal.GetLastPInvokeError()})";
        }
        finally
        {
            _ = Native.Close((int)ruleset);
        }
    }

    private static string? Allow(int ruleset, string root, ulong access, bool required)
    {
        if (!Directory.Exists(root))
        {
            return required ? $"landlock: {root} does not exist" : null;
        }

        var fd = Native.Open(root, Native.OPath | Native.OCloexec);
        if (fd < 0)
        {
            return $"landlock: open {root} failed (errno {Marshal.GetLastPInvokeError()})";
        }

        try
        {
            var rule = new PathBeneath { AllowedAccess = access, ParentFd = fd };
            var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<PathBeneath>());
            try
            {
                Marshal.StructureToPtr(rule, pointer, false);
                return Native.Syscall(AddRule, ruleset, RulePathBeneath, pointer, 0) == 0
                    ? null
                    : $"landlock: add rule {root} failed (errno {Marshal.GetLastPInvokeError()})";
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }
        }
        finally
        {
            _ = Native.Close(fd);
        }
    }
}
