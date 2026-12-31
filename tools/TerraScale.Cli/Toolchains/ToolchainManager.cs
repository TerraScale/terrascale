using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TerraScale.Cli.Toolchains;

internal sealed record ToolchainEnvironment(IReadOnlyDictionary<string, string> Variables, IReadOnlyList<string> PathEntries);
internal sealed record ToolchainFailure(string Message, string Code);
internal readonly union ToolchainResult(ToolchainEnvironment, ToolchainFailure);
internal sealed record ToolchainProgress(string Name, long BytesDone, long? BytesTotal);

internal static class ToolchainManager
{
    private static string? Env(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : null;

    private static string Root()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cache = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Caches")
            : Env("XDG_CACHE_HOME") ?? Path.Combine(home, ".cache");
        return Path.GetFullPath(Env("TS_CACHE_DIR") ?? Path.Combine(cache, "terrascale"));
    }

    internal static async ValueTask<ToolchainResult> EnsureAsync(string language, bool allowInstall, IProgress<ToolchainProgress>? progress, CancellationToken ct)
    {
        var paths = new List<string>();
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        var system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsLinux() ? "linux" : "unknown";
        var platform = system + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        try
        {
            if (language is "blood" or "kotlin" or "dart" or "swift" or "c" or "cpp" or "zig")
            {
                if (OperatingSystem.IsWindows())
                {
                    return new ToolchainFailure($"The {language} build uses Bash and Unix paths. Run ts build inside WSL with the Linux CLI.", "bash_required");
                }
                if (Find("bash") == null)
                {
                    return new ToolchainFailure("Add bash to PATH and retry.", "bash_required");
                }
            }
            var root = Root();
            foreach (var tool in Dependencies(language))
            {
                ct.ThrowIfCancellationRequested();
                if (tool == "swift-runtime" && (paths.Count == 0 ||
                    ((await ProbeAsync(Path.Combine(paths[0], "swiftc"), ["--version"], ct)).Length > 0 &&
                     (await ProbeAsync(Path.Combine(paths[0], "wasm-ld"), ["--version"], ct)).Length > 0)))
                {
                    continue;
                }
                if (await InstalledAsync(tool, variables, ct))
                {
                    continue;
                }
                var archives = Releases.For(tool, platform);
                if (archives.Length == 0)
                {
                    return new ToolchainFailure(Instructions(tool, platform), "toolchain_missing");
                }
                var path = Path.Combine(root, "toolchains", tool + "-" + platform + "-" + string.Join('-', archives.Select(a => a.Sha256[..12])));
                if (!Directory.Exists(path))
                {
                    if (!allowInstall)
                    {
                        return new ToolchainFailure(Instructions(tool, platform), "install_disabled");
                    }
                    if (!OperatingSystem.IsMacOS() && archives.Any(a => a.Url.EndsWith(".xz", StringComparison.Ordinal) || a.Url.EndsWith(".deb", StringComparison.Ordinal)) && Find("xz") == null)
                    {
                        return new ToolchainFailure("Install XZ Utils from https://tukaani.org/xz/ and put xz on PATH.", "xz_missing");
                    }
                    await ArchiveInstaller.InstallAsync(path, archives, progress, ct);
                }
                Configure(tool, root, path, paths, variables);
            }
            if (language == "rust" && variables.ContainsKey("ZIG"))
            {
                var wrapper = Path.Combine(root, "build", "rust", "host");
                Directory.CreateDirectory(wrapper);
                var linker = Path.Combine(wrapper, "cc");
                if (!File.Exists(linker) && OperatingSystem.IsLinux())
                {
                    var temp = linker + Guid.NewGuid().ToString("N");
                    await File.WriteAllTextAsync(temp, "#!/usr/bin/env bash\nexec \"$ZIG\" cc \"$@\"\n", ct);
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    File.Move(temp, linker, true);
                }
                paths.Add(wrapper);
            }
            return new ToolchainEnvironment(variables, paths);
        }
        catch (CryptographicException)
        {
            return new ToolchainFailure("Compiler checksum mismatch. Check your connection and retry.", "checksum_mismatch");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ToolchainFailure("Compiler download timed out. Check your connection and retry.", "download_timeout");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or ArgumentException)
        {
            return new ToolchainFailure($"Could not install {language} for {platform} ({e.GetType().Name}). Check the network and TS_CACHE_DIR permissions, then retry.", "install_failed");
        }
    }

    private static string[] Dependencies(string language) => language switch
    {
        "swift" when OperatingSystem.IsLinux() => ["swift", "swift-runtime"],
        "c" or "cpp" => ["zig"],
        "rust" when OperatingSystem.IsLinux() && Find("cc") == null => ["zig", "rust"],
        "blood" => ["blood", "wabt", "clang", "ts"],
        "csharp" or "dart" => [language, "ts"],
        "kotlin" => ["javac", language, "ts"],
        _ => [language]
    };

    private static string Instructions(string tool, string platform) => $"For {platform}, " + (tool switch
    {
        "go" => "install Go 1.27.5 from https://go.dev/dl/ and add go/bin to PATH.",
        "ts" => "install Bun 1.3.11 from https://bun.sh and add bun to PATH.",
        "rust" => "install Rust from https://rustup.rs and run rustup target add wasm32-wasip1.",
        "csharp" => "install the .NET 11 SDK from https://dotnet.microsoft.com/download/dotnet/11.0 and add dotnet to PATH.",
        "zig" => "install Zig 0.15.2 from https://ziglang.org/download/ and set ZIG to its executable.",
        "swift" or "swift-runtime" => "install Swift 6.2.3 and the matching WebAssembly SDK from https://swift.org/install/. Set WASM_SDK to its wasm32-unknown-wasip1 directory.",
        "clang" => "extract WASI SDK 29 from https://github.com/WebAssembly/wasi-sdk/releases/tag/wasi-sdk-29 and add its bin folder to PATH.",
        "dart" => "install Dart 3.14.5 from https://dart.dev/get-dart and add dart-sdk/bin to PATH.",
        "kotlin" => "extract kotlin-compiler-2.3.20.zip from https://github.com/JetBrains/kotlin/releases/tag/v2.3.20 and add kotlinc/bin to PATH.",
        "javac" => "install JDK 21 from https://adoptium.net/temurin/releases/?version=21 and add its bin folder to PATH.",
        "python" => "install Python 3.11 or newer from https://python.org/downloads/ and put python3 on PATH.",
        "blood" => "use Linux x64, Linux arm64 or Apple Silicon to build with Blood 0.0.28.",
        "wabt" => "add wasm2wat and wat2wasm from WABT 1.0.42 to PATH.",
        _ => "choose a supported TerraScale app language."
    });

    private static string? Find(string name)
    {
        foreach (var dir in (Env("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.IsPathFullyQualified(dir))
            {
                continue;
            }
            var file = Path.Combine(dir, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
            if (File.Exists(file))
            {
                return file;
            }
        }
        return null;
    }

    private static async Task<bool> InstalledAsync(string tool, Dictionary<string, string> variables, CancellationToken ct)
    {
        switch (tool)
        {
            case "clang":
                return await VersionAsync("clang", new(16, 0), ct) && await VersionAsync("wasm-ld", new(16, 0), ct);
            case "zig":
                var zigHome = Env("ZIG_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache/tsx/toolchains/zig");
                var zig = Env("ZIG") ?? Find("zig") ?? Path.Combine(zigHome, OperatingSystem.IsWindows() ? "zig.exe" : "zig");
                if (!(await ProbeAsync(zig, ["version"], ct)).StartsWith("0.15.2", StringComparison.Ordinal))
                {
                    return false;
                }
                variables["ZIG"] = zig!;
                return true;
            case "rust":
                return await VersionAsync("cargo", new(1, 88), ct) && await VersionAsync("rustc", new(1, 88), ct) &&
                    Directory.Exists((await ProbeAsync(Find("rustc"), ["--print", "target-libdir", "--target", "wasm32-wasip1"], ct)).Trim());
            case "go": return await VersionAsync("go", new(1, 26), ct);
            case "ts": return await VersionAsync("bun", new(1, 3), ct);
            case "csharp": return await VersionAsync("dotnet", new(11, 0), ct);
            case "python": return await VersionAsync("python3", new(3, 11), ct);
            case "dart": return (await ProbeAsync(Find("dart"), ["--version"], ct)).Contains("version: 3.14.5 ", StringComparison.Ordinal);
            case "javac": return await VersionAsync("javac", new(21, 0), ct) && await VersionAsync("java", new(21, 0), ct);
            case "kotlin":
                if (Find("kotlinc-js") is not string compiler)
                {
                    return false;
                }
                var version = Path.Combine(Path.GetDirectoryName(File.ResolveLinkTarget(compiler, true)?.FullName ?? compiler)!, "../build.txt");
                return File.Exists(version) && (await File.ReadAllTextAsync(version, ct)).StartsWith("2.3.20-", StringComparison.Ordinal);
            case "swift": return Directory.Exists(Env("WASM_SDK")) && await VersionAsync("swiftc", new(6, 2), ct);
            case "blood": return (await ProbeAsync(Find("blood"), ["--version"], ct)).StartsWith("blood 0.0.28 ", StringComparison.Ordinal);
            case "wabt":
                return (await ProbeAsync(Find("wasm2wat"), ["--version"], ct)).Trim() == "1.0.42" &&
                    (await ProbeAsync(Find("wat2wasm"), ["--version"], ct)).Trim() == "1.0.42";
            default: return false;
        }
    }

    private static async Task<bool> VersionAsync(string name, Version min, CancellationToken ct)
    {
        var result = await ProbeAsync(Find(name), [name == "go" ? "version" : "--version"], ct);
        return Version.TryParse(Regex.Match(result, @"\d+\.\d+").Value, out var actual) && actual >= min;
    }

    private static async Task<string> ProbeAsync(string? file, string[] args, CancellationToken ct)
    {
        if (file == null)
        {
            return "";
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var info = new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            info.WorkingDirectory = Path.GetDirectoryName(file)!;
            info.Environment["GOTOOLCHAIN"] = "local";
            info.Environment["RUSTUP_AUTO_INSTALL"] = "0";
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
                ct.ThrowIfCancellationRequested();
                return "";
            }
            return process.ExitCode == 0 ? await output + await error : "";
        }
        catch (Win32Exception)
        {
            return "";
        }
    }

    private static void Configure(string tool, string root, string path, List<string> paths, Dictionary<string, string> vars)
    {
        string Cache(string name) => Path.Combine(root, "build", tool, name);
        string Single() => Directory.GetDirectories(path).Single();
        switch (tool)
        {
            case "go":
                vars["GOROOT"] = Path.Combine(path, "go");
                vars["GOCACHE"] = Cache("build");
                vars["GOMODCACHE"] = Cache("modules");
                vars["GOTOOLCHAIN"] = "local";
                paths.Add(Path.Combine(path, "go/bin"));
                break;
            case "ts":
                paths.Add(Single());
                vars["BUN_INSTALL_CACHE_DIR"] = Cache("packages");
                vars["BUN_RUNTIME_TRANSPILER_CACHE_PATH"] = Cache("transpiler");
                break;
            case "rust":
                paths.Add(Path.Combine(path, "bin"));
                vars["CARGO_HOME"] = Cache("cargo");
                vars["CARGO_BUILD_BUILD_DIR"] = Cache("target/{workspace-path-hash}");
                vars["RUSTC"] = Path.Combine(path, "bin", OperatingSystem.IsWindows() ? "rustc.exe" : "rustc");
                break;
            case "csharp":
                paths.Add(path);
                vars["DOTNET_ROOT"] = path;
                vars["DOTNET_CLI_HOME"] = Cache("home");
                vars["NUGET_PACKAGES"] = Cache("packages");
                vars["NUGET_HTTP_CACHE_PATH"] = Cache("http");
                break;
            case "zig":
                vars["ZIG_HOME"] = Single();
                vars["ZIG"] = Path.Combine(vars["ZIG_HOME"], OperatingSystem.IsWindows() ? "zig.exe" : "zig");
                paths.Add(vars["ZIG_HOME"]);
                vars["ZIG_GLOBAL_CACHE_DIR"] = Cache("global");
                vars["ZIG_LOCAL_CACHE_DIR"] = Cache("local");
                break;
            case "clang":
                paths.Add(Path.Combine(Single(), "bin"));
                break;
            case "blood":
                vars["XDG_CACHE_HOME"] = Cache("cache");
                paths.Add(path);
                break;
            case "wabt":
                paths.Add(Path.Combine(Single(), "bin"));
                break;
            case "python":
                paths.Add(Path.Combine(path, OperatingSystem.IsWindows() ? "python" : "python/bin"));
                break;
            case "javac":
                vars["JAVA_HOME"] = OperatingSystem.IsMacOS() ? Path.Combine(Single(), "Contents/Home") : Single();
                paths.Add(Path.Combine(vars["JAVA_HOME"], "bin"));
                break;
            case "swift-runtime":
                var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "aarch64-linux-gnu" : "x86_64-linux-gnu";
                var libraries = Path.Combine(path, "lib", arch) + ":" + Path.Combine(path, "usr/lib", arch);
                vars["LD_LIBRARY_PATH"] = Env("LD_LIBRARY_PATH") is string current ? libraries + ":" + current : libraries;
                break;
            case "swift":
                var compiler = OperatingSystem.IsMacOS()
                    ? Path.Combine(path, "swift/swift-6.2.3-RELEASE-osx-package.pkg/Payload/usr/bin/swiftc")
                    : Path.Combine(Directory.GetDirectories(path, "swift-*-ubuntu*").Single(), "usr/bin/swiftc");
                paths.Add(Path.GetDirectoryName(compiler)!);
                vars["CLANG_MODULE_CACHE_PATH"] = Cache("modules");
                vars["WASM_SDK"] = Path.Combine(path, "swift-6.2.3-RELEASE_wasm.artifactbundle/swift-6.2.3-RELEASE_wasm/wasm32-unknown-wasip1");
                break;
            case "dart":
                paths.Add(Path.Combine(path, "dart-sdk/bin"));
                vars["DART_SUPPRESS_ANALYTICS"] = "true";
                vars["PUB_CACHE"] = Cache("pub");
                break;
            case "kotlin":
                paths.Add(Path.Combine(path, "kotlinc/bin"));
                vars["TS_KOTLIN_CACHE"] = Cache("libraries");
                break;
        }
    }
}
