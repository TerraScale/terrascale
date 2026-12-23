using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TerraScale.Sandbox;

public enum SandboxProfile
{
    Runtime,
    Compiler,
}

[Flags]
public enum SandboxLayers
{
    None = 0,
    Landlock = 1,
    Seccomp = 2,
    All = Landlock | Seccomp,
}

public enum SandboxIsolation
{
    Kernel,
    Gvisor,
}

public sealed record SandboxPolicy(
    SandboxProfile Profile,
    IReadOnlyList<string> ReadOnlyRoots,
    string? WritableDirectory,
    SandboxLayers Layers = SandboxLayers.All)
{
    public SandboxIsolation Isolation { get; init; } = SandboxIsolation.Kernel;

    public static SandboxPolicy Runtime(params string[] extraReadOnlyRoots) =>
        new(SandboxProfile.Runtime, [.. DefaultRoots(), .. extraReadOnlyRoots], null);

    public static SandboxPolicy RuntimeUnderGvisor() =>
        new(SandboxProfile.Runtime, [], null, SandboxLayers.Seccomp) { Isolation = SandboxIsolation.Gvisor };

    public static SandboxPolicy Compiler(string writableDirectory, params string[] toolRoots) =>
        new(SandboxProfile.Compiler, [.. DefaultRoots(), .. toolRoots], writableDirectory);

    public static string[] ToolRoots(params string[] tools)
    {
        var roots = new List<string>();
        foreach (var tool in tools.Select(Path.GetFullPath))
        {
            var real = File.Exists(tool) ? new FileInfo(tool).ResolveLinkTarget(true)?.FullName : null;
            foreach (var directory in new[] { Path.GetDirectoryName(tool), real is null ? null : Path.GetDirectoryName(real) })
            {
                if (directory is not null && !roots.Contains(directory))
                {
                    roots.Add(directory);
                }
            }
        }

        return [.. roots];
    }

    private static readonly string[] SystemLibraries = ["/usr/lib", "/lib", "/lib64", "/usr/lib64"];

    private static readonly string[] Loaders = ["/lib64/ld-linux-x86-64.so.2", "/lib/ld-linux-aarch64.so.1"];

    public static IReadOnlyList<string> DefaultRoots()
    {
        var roots = new List<string> { AppContext.BaseDirectory, RuntimeEnvironment.GetRuntimeDirectory() };
        roots.AddRange(SystemLibraries.Where(Directory.Exists));
        foreach (var loader in Loaders.Where(File.Exists))
        {
            if (Path.GetDirectoryName(new FileInfo(loader).ResolveLinkTarget(true)?.FullName) is { } real && !roots.Contains(real))
            {
                roots.Add(real);
            }
        }

        return roots;
    }
}

public sealed record SandboxState(
    SandboxProfile Profile,
    int LandlockAbi,
    bool Landlock,
    bool Seccomp,
    bool NoNewPrivileges,
    bool NonDumpable,
    bool ParentDeathSignal,
    bool LowestPriority,
    bool FirstToBeKilled,
    string? Problem)
{
    public bool Gvisor { get; init; }

    public bool Complete => Problem is null;
}

public static class ProcessSandbox
{
    public const int MinimumLandlockAbi = 8;

    public static SandboxState Apply(SandboxPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!OperatingSystem.IsLinux())
        {
            return Refused(policy, "sandbox: Linux is required");
        }

        if (policy.Profile == SandboxProfile.Compiler && string.IsNullOrEmpty(policy.WritableDirectory))
        {
            return Refused(policy, "sandbox: the compiler profile needs a writable directory");
        }

        Warm();
        var firstToBeKilled = Priority.FirstToBeKilled();
        var deathSignal = Native.Prctl(Native.PrSetPdeathsig, Native.SigKill, 0, 0, 0) == 0;
        var nonDumpable = Native.Prctl(Native.PrSetDumpable, 0, 0, 0, 0) == 0;
        var noNewPrivileges = Native.Prctl(Native.PrSetNoNewPrivs, 1, 0, 0, 0) == 0;
        var lowest = Priority.Lowest();
        var abi = Landlock.Version();
        var gvisor = Gvisor.Detected();
        var landlockProblem = policy.Isolation == SandboxIsolation.Gvisor
            ? gvisor ? null : "gvisor: the runner is not running under gVisor, so the gVisor policy without Landlock is refused"
            : !policy.Layers.HasFlag(SandboxLayers.Landlock)
            ? "test: the landlock layer is switched off"
            : abi < MinimumLandlockAbi
                ? $"landlock: the kernel offers ABI {abi}, and ABI {MinimumLandlockAbi} or newer is required (Linux 7.0)"
                : Landlock.Restrict(policy.ReadOnlyRoots, policy.WritableDirectory);
        var seccompProblem = policy.Layers.HasFlag(SandboxLayers.Seccomp)
            ? SeccompFilter.Install(policy.Profile)
            : "test: the seccomp layer is switched off";
        var problem = (deathSignal, noNewPrivileges, nonDumpable, lowest, firstToBeKilled) switch
        {
            (false, _, _, _, _) => "prctl: parent death signal failed",
            (_, false, _, _, _) => "prctl: no_new_privs failed",
            (_, _, false, _, _) => "prctl: dumpable flag could not be cleared",
            (_, _, _, false, _) => "priority: the lowest CPU priority could not be set on every thread",
            (_, _, _, _, false) => "memory: oom_score_adj could not be raised to 1000",
            (true, true, true, true, true) => landlockProblem ?? seccompProblem,
        };
        var landlock = policy.Isolation == SandboxIsolation.Kernel && landlockProblem is null;
        return new SandboxState(policy.Profile, abi, landlock, seccompProblem is null, noNewPrivileges, nonDumpable, deathSignal, lowest, firstToBeKilled, problem) { Gvisor = gvisor };
    }

    public static string? Steady() => OperatingSystem.IsLinux() ? SeccompFilter.InstallSteady() : "sandbox: Linux is required";

    private static SandboxState Refused(SandboxPolicy policy, string problem) =>
        new(policy.Profile, 0, false, false, false, false, false, false, false, problem);

    [SuppressMessage("Security", "CA5350", Justification = "Loads the SHA-1 provider before the sandbox closes the file system.")]
    private static void Warm()
    {
        Span<byte> buffer = stackalloc byte[32];
        RandomNumberGenerator.Fill(buffer);
        _ = SHA1.HashData(buffer);
        _ = SHA256.HashData(buffer);
        _ = SHA384.HashData(buffer);
        _ = SHA512.HashData(buffer);
        _ = HMACSHA1.HashData(buffer, buffer);
        _ = HMACSHA256.HashData(buffer, buffer);
        _ = HMACSHA384.HashData(buffer, buffer);
        _ = HMACSHA512.HashData(buffer, buffer);
        using var rsa = RSA.Create(2048);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _ = rsa.SignData(buffer, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        _ = ecdsa.SignData(buffer, HashAlgorithmName.SHA256);
    }
}
