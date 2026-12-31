using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Cli.Updates;

internal static class SelfUpdater
{
    public static async ValueTask<int?> RunAtStartupAsync(string[] args, CancellationToken ct)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected
            || args.Contains("--json", StringComparer.OrdinalIgnoreCase)
            || Environment.GetEnvironmentVariable("CI") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("TS_NO_UPDATE") == "1"
            || Environment.GetEnvironmentVariable("TS_UPDATED") == "1"
            || Environment.ProcessPath is not { } path)
        {
            return null;
        }

        Process? child;
        try
        {
            var metadata = typeof(SelfUpdater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .ToDictionary(x => x.Key, x => x.Value);
            if (!metadata.TryGetValue("CliKey", out var key) || string.IsNullOrEmpty(key))
            {
                return null;
            }

            var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".terrascale");
            Directory.CreateDirectory(home);
            using var gate = new FileStream(Path.Combine(home, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var stamp = Path.Combine(home, "last-check");
            var now = TimeProvider.System.GetUtcNow();
            if (long.TryParse(await ReadStampAsync(stamp, ct), CultureInfo.InvariantCulture, out var last)
                && now.ToUnixTimeSeconds() - last is >= 0 and < 21600)
            {
                return null;
            }
            await File.WriteAllTextAsync(stamp, now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ct);
            var name = "ts-" + metadata["CliRid"] + (OperatingSystem.IsWindows() ? ".exe" : "");
            using var http = new HttpClient
            {
                BaseAddress = new Uri(metadata["CliFeed"]!),
                MaxResponseContentBufferSize = 4096,
            };
            using var check = CancellationTokenSource.CreateLinkedTokenSource(ct);
            check.CancelAfter(TimeSpan.FromSeconds(2));
            var manifest = await http.GetByteArrayAsync(name + ".manifest", check.Token);
            var fields = Encoding.ASCII.GetString(manifest).TrimEnd().Split(' ');
            if (fields.Length != 4 || fields[1] != name || !Version.TryParse(fields[0], out var version)
                || version.Build < 0 || version.Revision >= 0 || version.ToString() != fields[0]
                || version <= Version.Parse(metadata["CliVersion"]!)
                || !long.TryParse(fields[3], CultureInfo.InvariantCulture, out var length) || length <= 0)
            {
                return null;
            }
            var asset = new Uri(http.BaseAddress!, $"../cli-v{version}/{name}");
            var signature = await http.GetByteArrayAsync(asset.AbsoluteUri + ".sig", check.Token);
            using var signer = ECDsa.Create();
            signer.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
            if (!signer.VerifyData(manifest, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            {
                return null;
            }

            child = await InstallAsync(http, asset, fields[2], length, path, args, ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException
            or OperationCanceledException or CryptographicException or FormatException or ArgumentException
            or System.ComponentModel.Win32Exception or NotSupportedException or InvalidOperationException)
        {
            return null;
        }

        if (child is null)
        {
            return null;
        }
        using (child)
        {
            await child.WaitForExitAsync(CancellationToken.None);
            return child.ExitCode;
        }
    }

    private static async Task<string> ReadStampAsync(string path, CancellationToken ct) =>
        File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : "";

    private static async Task<Process?> InstallAsync(HttpClient http, Uri asset, string hash, long length, string path, string[] args, CancellationToken ct)
    {
        var temp = path + "." + Path.GetRandomFileName();
        var backup = temp + ".old";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            if (!await DownloadAsync(http, asset, hash, length, temp, timeout.Token))
            {
                return null;
            }
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            var start = new ProcessStartInfo(path) { UseShellExecute = false };
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }
            start.Environment["TS_UPDATED"] = "1";
            File.Copy(path, backup);
            Replace(temp, path);
            Process? child = null;
            try
            {
                child = Process.Start(start);
                return child;
            }
            finally
            {
                if (child is null)
                {
                    Replace(backup, path);
                }
            }
        }
        finally
        {
            Cleanup(temp);
            Cleanup(backup);
        }
    }

    private static void Cleanup(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void Replace(string from, string to)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsRename.Replace(from, to);
        }
        else
        {
            File.Move(from, to, overwrite: true);
        }
    }

    private static async Task<bool> DownloadAsync(HttpClient http, Uri asset, string hash, long length, string temp, CancellationToken ct)
    {
        using var response = await http.GetAsync(asset, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        var shown = -1;
        try
        {
            while (await source.ReadAsync(buffer, ct) is var count and > 0)
            {
                if (file.Position + count > length)
                {
                    return false;
                }
                digest.AppendData(buffer, 0, count);
                await file.WriteAsync(buffer.AsMemory(0, count), ct);
                var progress = (int)(file.Position * 20 / length);
                if (progress != shown)
                {
                    Console.Error.Write($"\rUpdating ts [{new string('=', progress)}{new string(' ', 20 - progress)}]");
                    shown = progress;
                }
            }
            return file.Position == length && Convert.ToHexStringLower(digest.GetHashAndReset()) == hash;
        }
        finally
        {
            if (shown >= 0)
            {
                Console.Error.WriteLine();
            }
        }
    }
}
