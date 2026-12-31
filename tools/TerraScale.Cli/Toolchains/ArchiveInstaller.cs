using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace TerraScale.Cli.Toolchains;

internal static class ArchiveInstaller
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(5) };

    internal static async Task InstallAsync(string path, Archive[] archives, IProgress<ToolchainProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await AcquireAsync(path + ".lock", ct);
        if (Directory.Exists(path))
        {
            return;
        }
        var temp = Directory.CreateDirectory(path + "." + Guid.NewGuid().ToString("N")).FullName;
        try
        {
            var output = Directory.CreateDirectory(Path.Combine(temp, "output")).FullName;
            foreach (var archive in archives)
            {
                var file = Path.Combine(temp, "download");
                await DownloadAsync(archive, file, progress, ct);
                var folder = archive.Component == null ? output : Directory.CreateDirectory(Path.Combine(temp, archive.Component)).FullName;
                await ExtractAsync(archive.Url, file, folder, ct);
                if (archive.Component != null)
                {
                    var source = Path.Combine(Directory.GetDirectories(folder).Single(), archive.Component);
                    Merge(source, output, ct);
                }
            }
            if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(output, "python/python.exe"))
                && !File.Exists(Path.Combine(output, "python/python3.exe")))
            {
                File.Copy(Path.Combine(output, "python/python.exe"), Path.Combine(output, "python/python3.exe"));
            }
            Directory.Move(output, path);
        }
        finally
        {
            Directory.Delete(temp, true);
        }
    }

    private static void Merge(string source, string target, CancellationToken ct)
    {
        foreach (var item in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            var dest = Path.Combine(target, item.Name);
            if (item is DirectoryInfo dir)
            {
                if (!Directory.Exists(dest))
                {
                    dir.MoveTo(dest);
                }
                else if (dir.LinkTarget != null || new DirectoryInfo(dest).LinkTarget != null)
                {
                    throw new InvalidDataException();
                }
                else
                {
                    Merge(dir.FullName, dest, ct);
                }
            }
            else
            {
                File.Move(item.FullName, dest, true);
            }
        }
    }

    private static async Task<FileStream> AcquireAsync(string path, CancellationToken ct)
    {
        var start = TimeProvider.System.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromMinutes(30))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, ct);
            }
        }
    }

    private static async Task DownloadAsync(Archive archive, string file, IProgress<ToolchainProgress>? progress, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        ct = timeout.Token;
        var name = Path.GetFileName(archive.Url);
        var total = archive.Bytes;
        progress?.Report(new(name, 0, total));
        using var response = await Client.GetAsync(archive.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(file);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        while (await stream.ReadAsync(buffer, ct) is var count && count > 0)
        {
            if (output.Position + count > total)
            {
                throw new InvalidDataException();
            }
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
            progress?.Report(new(name, output.Position, total));
        }
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != archive.Sha256)
        {
            throw new CryptographicException();
        }
    }

    private static async Task ExtractDebAsync(string file, string folder, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(file, ct);
        if (!bytes.AsSpan().StartsWith("!<arch>\n"u8))
        {
            throw new InvalidDataException();
        }
        for (var offset = 8; offset <= bytes.Length - 60;)
        {
            var header = bytes.AsSpan(offset, 60);
            if (!int.TryParse(header.Slice(48, 10).Trim((byte)' '), out var size) || size < 0 || size > bytes.Length - offset - 60)
            {
                throw new InvalidDataException();
            }
            offset += 60;
            if (header.StartsWith("data.tar.xz "u8))
            {
                var payload = file + ".xz";
                await File.WriteAllBytesAsync(payload, bytes.AsMemory(offset, size), ct);
                await ExtractAsync(payload, payload, folder, ct);
                return;
            }
            offset += size + (size & 1);
        }
        throw new InvalidDataException();
    }

    private static async Task ExtractAsync(string url, string file, string folder, CancellationToken ct)
    {
        if (url.EndsWith(".deb", StringComparison.Ordinal))
        {
            await ExtractDebAsync(file, folder, ct);
            return;
        }
        if ((OperatingSystem.IsMacOS() && (url.EndsWith(".pkg", StringComparison.Ordinal) || url.EndsWith(".xz", StringComparison.Ordinal))) ||
            (OperatingSystem.IsLinux() && url.StartsWith("https://download.swift.org/", StringComparison.Ordinal)))
        {
            var command = url.EndsWith(".pkg", StringComparison.Ordinal)
                ? new ProcessStartInfo("/usr/sbin/pkgutil", ["--expand-full", file, Path.Combine(folder, "swift")])
                : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "/usr/bin/tar" : "tar", ["--no-same-owner", "--no-same-permissions", "-xf", file, "-C", folder]);
            command.UseShellExecute = false;
            using var expand = Process.Start(command)!;
            try
            {
                await expand.WaitForExitAsync(ct);
                if (expand.ExitCode != 0)
                {
                    throw new InvalidDataException();
                }
            }
            finally
            {
                if (!expand.HasExited)
                {
                    expand.Kill(true);
                }
            }
            return;
        }
        if (url.EndsWith(".zip", StringComparison.Ordinal))
        {
            await ZipFile.ExtractToDirectoryAsync(file, folder, ct);
            return;
        }
        if (url.EndsWith(".xz", StringComparison.Ordinal))
        {
            using var process = Process.Start(new ProcessStartInfo("xz", ["-dc", file]) { RedirectStandardOutput = true, UseShellExecute = false })!;
            try
            {
                await TarFile.ExtractToDirectoryAsync(process.StandardOutput.BaseStream, folder, false, ct);
                await process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);
                await process.WaitForExitAsync(ct);
                if (process.ExitCode != 0)
                {
                    throw new InvalidDataException();
                }
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
            }
            return;
        }
        await using var input = File.OpenRead(file);
        await using var gzip = new GZipStream(input, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gzip, folder, false, ct);
    }
}
